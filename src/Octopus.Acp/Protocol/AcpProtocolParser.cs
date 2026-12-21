using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Octopus.Acp.Dialects;
using Octopus.Core.Agents;
using Octopus.Core.Common;

namespace Octopus.Acp.Protocol;

/// <summary>Zero-reflection <see cref="JsonElement"/> parsers and request builders for ACP schema-v1.21.0 + v2 preview.</summary>
public static partial class AcpProtocolParser
{
    private const string CodexUserInputOtherOption = "None of the above";
    private const string CodexUserInputOtherDescription = "Provide a different answer in the note field.";

    public static AcpInitializeResult ParseInitialize(JsonElement root)
    {
        var protocolVersion = TryInt(root, "protocolVersion") ?? AcpProtocolConstants.ProtocolVersion;
        var v2Info = TryObj(root, "info");
        var v2Caps = TryObj(root, "capabilities");
        var result = new AcpInitializeResult
        {
            ProtocolVersion = protocolVersion,
            UsesV2WireFormat = protocolVersion >= 2 && (v2Info is not null || v2Caps is not null),
            RawMeta = TryClone(root, "_meta"),
        };

        if ((result.UsesV2WireFormat ? v2Info : TryObj(root, "agentInfo")) is { } info)
        {
            result.AgentInfo = new AcpImplementation
            {
                Name = TryStr(info, "name") ?? "",
                Title = TryStr(info, "title"),
                Version = TryStr(info, "version") ?? "",
            };
        }

        if (result.UsesV2WireFormat)
        {
            result.AgentCapabilities = ParseV2AgentCapabilities(TryObj(root, "capabilities"));
        }
        else if (TryObj(root, "agentCapabilities") is { } caps)
        {
            result.AgentCapabilities.LoadSession = TryBool(caps, "loadSession") == true;
            if (TryObj(caps, "promptCapabilities") is { } pc)
            {
                result.AgentCapabilities.PromptCapabilities = new AcpPromptCapabilities
                {
                    Image = TryBool(pc, "image") == true,
                    Audio = TryBool(pc, "audio") == true,
                    EmbeddedContext = TryBool(pc, "embeddedContext") == true,
                };
            }
            if (TryObj(caps, "mcpCapabilities") is { } mc)
            {
                result.AgentCapabilities.McpCapabilities = new AcpMcpCapabilities
                {
                    Http = TryBool(mc, "http") == true,
                    Sse = TryBool(mc, "sse") == true,
                };
            }
            if (TryObj(caps, "auth") is { } ac)
            {
                result.AgentCapabilities.AuthCapabilities = new AcpAuthCapabilities
                {
                    Logout = HasNonNull(ac, "logout") && TryBool(ac, "logout") != false,
                    Terminal = HasNonNull(ac, "terminal") && TryBool(ac, "terminal") != false,
                };
            }
            if (TryObj(caps, "sessionCapabilities") is { } sc)
            {
                result.AgentCapabilities.SessionCapabilities = new AcpSessionCapabilities
                {
                    SupportsList = HasNonNull(sc, "list"),
                    SupportsDelete = HasNonNull(sc, "delete"),
                    SupportsFork = HasNonNull(sc, "fork"),
                    SupportsResume = HasNonNull(sc, "resume"),
                    SupportsClose = HasNonNull(sc, "close"),
                    SupportsAdditionalDirectories = HasNonNull(sc, "additionalDirectories"),
                    SupportsArchive = HasNonNull(sc, "archive"),
                    SupportsCompaction = HasNonNull(sc, "compaction"),
                    SupportsCursors = HasNonNull(sc, "cursors"),
                };
            }
        }

        if (TryArr(root, "authMethods") is { } auths)
        {
            foreach (var a in auths.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object) continue;
                var id = TryStr(a, result.UsesV2WireFormat ? "methodId" : "id");
                if (string.IsNullOrEmpty(id)) continue;
                var method = new AcpAuthMethod
                {
                    Id = id,
                    Name = TryStr(a, "name") ?? id,
                    Description = TryStr(a, "description"),
                    Type = TryStr(a, "type"),
                    Link = TryStr(a, "link"),
                };
                if (TryArr(a, "args") is { } argsEl)
                {
                    method.Args = argsEl.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString()!)
                        .ToList();
                }
                if ((TryArr(a, "vars") ?? TryArr(a, "envVars")) is { } varsEl)
                {
                    List<AcpAuthEnvVar> envVars = [with(capacity: varsEl.GetArrayLength())];
                    foreach (var v in varsEl.EnumerateArray())
                    {
                        if (v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } nameStr)
                        {
                            envVars.Add(new AcpAuthEnvVar { Name = nameStr });
                        }
                        else if (v.ValueKind == JsonValueKind.Object && TryStr(v, "name") is { Length: > 0 } varName)
                        {
                            envVars.Add(new AcpAuthEnvVar
                            {
                                Name = varName,
                                Label = TryStr(v, "label"),
                                Secret = TryBool(v, "secret") ?? true,
                                Link = TryStr(v, "link"),
                            });
                        }
                    }
                    if (envVars.Count > 0) method.EnvVars = envVars;
                }
                result.AuthMethods.Add(method);
            }
        }

        return result;
    }

    private static AcpAgentCapabilities ParseV2AgentCapabilities(JsonElement? capabilities)
    {
        var session = TryObj(capabilities, "session");
        var prompt = TryObj(session, "prompt");
        var mcp = TryObj(session, "mcp");
        var auth = TryObj(capabilities, "auth");
        return new AcpAgentCapabilities
        {
            PromptCapabilities = new AcpPromptCapabilities
            {
                Image = TryObj(prompt, "image") is not null,
                Audio = TryObj(prompt, "audio") is not null,
                EmbeddedContext = TryObj(prompt, "embeddedContext") is not null,
            },
            McpCapabilities = new AcpMcpCapabilities
            {
                Http = TryObj(mcp, "http") is not null,
                Sse = TryObj(mcp, "sse") is not null,
            },
            AuthCapabilities = new AcpAuthCapabilities
            {
                Logout = auth is not null,
                Terminal = TryObj(auth, "terminal") is not null,
            },
            SessionCapabilities = new AcpSessionCapabilities
            {
                SupportsList = true,
                SupportsClose = true,
                SupportsResume = true,
                SupportsDelete = TryObj(session, "delete") is not null,
                SupportsFork = TryObj(session, "fork") is not null,
                SupportsArchive = TryObj(session, "archive") is not null,
                SupportsAdditionalDirectories = TryObj(session, "additionalDirectories") is not null,
            },
        };
    }

    public static AcpSessionStartResult ParseSessionStart(
        string kind,
        string? fallbackSessionId,
        JsonElement root,
        IAcpDialect? dialect = null)
    {
        var cmdsArr = TryArr(root, "availableCommands") ?? TryArr(root, "commands");
        return new AcpSessionStartResult
        {
            Kind = kind,
            SessionId = TryStr(root, "sessionId") ?? fallbackSessionId ?? "",
            Modes = TryObj(root, "modes") is { } m ? ParseModeState(m) : null,
            ConfigOptions = TryArr(root, "configOptions") is { } c ? ParseConfigOptions(c) : [],
            Models = TryObj(root, "models") is { } md ? ParseModelState(md) : null,
            AvailableCommands = cmdsArr is { } cmds ? ParseAvailableCommands(cmds, dialect ?? GenericAcpDialect.Instance) : null,
        };
    }

    public static AcpSessionModeState ParseModeState(JsonElement obj)
    {
        var state = new AcpSessionModeState
        {
            CurrentModeId = TryStr(obj, "currentModeId") ?? "",
        };
        if (TryArr(obj, "availableModes") is { } arr)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = TryStr(item, "id");
                if (string.IsNullOrEmpty(id)) continue;
                state.AvailableModes.Add(new AcpSessionMode
                {
                    Id = id,
                    Name = TryStr(item, "name") ?? id,
                    Description = TryStr(item, "description"),
                });
            }
        }
        return state;
    }

    public static List<AcpSessionConfigOption> ParseConfigOptions(JsonElement arr)
    {
        if (arr.ValueKind != JsonValueKind.Array) return [];
        List<AcpSessionConfigOption> list = [with(capacity: arr.GetArrayLength())];
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = TryStr(item, "id") ?? TryStr(item, "configId");
            if (string.IsNullOrEmpty(id)) continue;
            var type = TryStr(item, "type") ?? "select";
            var opt = new AcpSessionConfigOption
            {
                Id = id,
                Name = TryStr(item, "name") ?? id,
                Description = TryStr(item, "description"),
                Category = TryStr(item, "category"),
                Type = type,
            };
            if (type == "boolean")
            {
                opt.CurrentBoolValue = TryBool(item, "currentValue");
            }
            else
            {
                opt.CurrentValue = TryStr(item, "currentValue");
                if (TryArr(item, "options") is { } optsEl)
                {
                    foreach (var entry in optsEl.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.Object) continue;
                        if (TryArr(entry, "options") is { } grouped)
                        {
                            var groupName = TryStr(entry, "name") ?? TryStr(entry, "group");
                            foreach (var sub in grouped.EnumerateArray())
                            {
                                AddSelectOption(opt.Options, sub, groupName);
                            }
                        }
                        else
                        {
                            AddSelectOption(opt.Options, entry, null);
                        }
                    }
                }
            }
            list.Add(opt);
        }
        return list;
    }

    public static AcpSessionModelState ParseModelState(JsonElement obj)
    {
        var state = new AcpSessionModelState
        {
            CurrentModelId = TryStr(obj, "currentModelId") ?? "",
        };
        if (TryArr(obj, "availableModels") is { } arr)
        {
            foreach (var m in arr.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                var id = TryStr(m, "modelId");
                if (string.IsNullOrEmpty(id)) continue;
                state.AvailableModels.Add(new AcpModelInfo
                {
                    ModelId = id,
                    Name = TryStr(m, "name") ?? id,
                    Description = TryStr(m, "description"),
                    Meta = TryClone(m, "_meta"),
                });
            }
        }
        return state;
    }

    public static AcpPromptResult ParsePromptResult(JsonElement root)
    {
        var result = new AcpPromptResult
        {
            StopReason = TryStr(root, "stopReason") ?? "end_turn",
            Meta = TryClone(root, "_meta"),
        };
        if (TryObj(root, "usage") is { } u)
        {
            result.Usage = new AcpUsage
            {
                TotalTokens = TryLong(u, "totalTokens") ?? 0,
                InputTokens = TryLong(u, "inputTokens") ?? 0,
                OutputTokens = TryLong(u, "outputTokens") ?? 0,
                ThoughtTokens = TryLong(u, "thoughtTokens"),
                CachedReadTokens = TryLong(u, "cachedReadTokens"),
                CachedWriteTokens = TryLong(u, "cachedWriteTokens"),
            };
        }
        return result;
    }

    public static AcpToolCallUpdate ParseToolCallUpdate(
        JsonElement obj,
        IAcpDialect dialect,
        string? inheritedKind = null,
        string? inheritedName = null)
    {
        // Borrow live JsonElement views from the caller's JsonDocument during parse + dialect normalization
        // so we avoid cloning multi-KB rawInput / rawOutput / _meta payloads on every streaming tool update.
        var rawInputView = TryProp(obj, "rawInput") ?? TryProp(obj, "args");
        var rawOutputView = TryProp(obj, "rawOutput");
        var metaView = TryProp(obj, "_meta");

        var tc = new AcpToolCallUpdate
        {
            ToolCallId = TryStr(obj, "toolCallId") ?? "",
            Title = TryStr(obj, "title"),
            Name = TryStr(obj, "name"),
            Kind = TryStr(obj, "kind"),
            Status = TryStr(obj, "status"),
            RawInput = rawInputView,
            RawOutput = rawOutputView,
            Meta = metaView,
        };

        if (TryArr(obj, "locations") is { } locs)
        {
            foreach (var loc in locs.EnumerateArray())
            {
                if (loc.ValueKind != JsonValueKind.Object) continue;
                var path = TryStr(loc, "path");
                if (!string.IsNullOrEmpty(path))
                {
                    tc.Locations.Add(new AcpToolLocation { Path = path, Line = TryInt(loc, "line") });
                }
            }
        }

        if (TryArr(obj, "content") is { } contents)
        {
            foreach (var block in contents.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                var bType = TryStr(block, "type");
                if (bType == "diff")
                {
                    ReadToolDiff(block, tc.Diffs);
                }
                else if (bType == "terminal")
                {
                    var termId = TryStr(block, "terminalId");
                    if (!string.IsNullOrWhiteSpace(termId) && !tc.TerminalIds.Contains(termId, StringComparer.Ordinal))
                    {
                        tc.TerminalIds.Add(termId);
                    }
                }
                else if (bType == "session")
                {
                    var childSid = TryStr(block, "sessionId");
                    if (!string.IsNullOrWhiteSpace(childSid))
                    {
                        AddUniqueTargetSubagentId(tc, childSid);
                        tc.SubagentChildSessionId ??= childSid;
                    }
                }
                else if (bType == "content" && TryObj(block, "content") is { } inner)
                {
                    if (ExtractImageContent(inner) is { } img)
                    {
                        AddUniqueImage(tc.Images, img);
                    }
                    else
                    {
                        var text = ExtractContentBlockText(inner);
                        if (!string.IsNullOrEmpty(text)) tc.TextOutputs.Add(text);
                    }
                }
                else if (ExtractImageContent(block) is { } directImg)
                {
                    AddUniqueImage(tc.Images, directImg);
                }
            }
        }

        // Extract generic command/stdout/stderr/exitCode and subagent/workflow/background metadata before dialect hook.
        var codexMeta = TryObj(tc.Meta, "codex") ?? TryObj(tc.Meta, "openai");
        tc.ParentToolCallId ??= TryStr(obj, "parentToolCallId")
            ?? TryStr(obj, "parentToolUseId")
            ?? TryStr(obj, "parent_tool_use_id")
            ?? TryStr(tc.Meta, "parentToolCallId")
            ?? TryStr(tc.Meta, "parentToolUseId")
            ?? TryStr(tc.Meta, "parent_tool_use_id")
            ?? TryStr(TryObj(tc.Meta, "claudeCode"), "parentToolUseId")
            ?? TryStr(TryObj(tc.Meta, "claudeCode"), "parent_tool_use_id")
            ?? TryStr(codexMeta, "parentToolCallId")
            ?? TryStr(codexMeta, "parentToolUseId")
            ?? TryStr(codexMeta, "parent_tool_use_id")
            ?? TryStr(codexMeta, "parentThreadId")
            ?? TryStr(codexMeta, "parent_thread_id");

        tc.Name ??= TryStr(TryObj(tc.Meta, "claudeCode"), "toolName")
            ?? TryStr(tc.Meta, "codebuddy.ai/toolName")
            ?? TryStr(tc.Meta, "toolName");

        if (tc.RawInput is { ValueKind: JsonValueKind.Object } rawIn)
        {
            tc.Command ??= TryStr(rawIn, "command") ?? TryStr(rawIn, "cmd");
            tc.WorkingDirectory ??= TryStr(rawIn, "cwd");
            tc.Description ??= TryStr(rawIn, "description") ?? TryStr(rawIn, "toolSummary");
            if (TryBool(rawIn, "run_in_background") == true || TryBool(rawIn, "runInBackground") == true || TryBool(rawIn, "background") == true || TryBool(rawIn, "IsDaemon") == true)
            {
                tc.IsBackground = true;
            }
            tc.SubagentType ??= TryStr(rawIn, "subagent_type")
                ?? TryStr(rawIn, "subagentType")
                ?? TryStr(rawIn, "subagent_name")
                ?? TryStr(rawIn, "subagentName")
                ?? TryStr(rawIn, "agent_type")
                ?? TryStr(rawIn, "agentType")
                ?? TryStr(rawIn, "agent_role")
                ?? TryStr(rawIn, "agentRole")
                ?? TryStr(rawIn, "TypeName")
                ?? TryStr(rawIn, "typeName");
            var model = TryStr(rawIn, "model") ?? TryStr(rawIn, "Model");
            if (!string.IsNullOrWhiteSpace(model) && !string.Equals(model, "inherit", StringComparison.OrdinalIgnoreCase))
            {
                tc.SubagentModel ??= model;
            }
            var isolation = TryStr(rawIn, "isolation") ?? TryStr(rawIn, "Workspace") ?? TryStr(rawIn, "workspace");
            if (!string.IsNullOrWhiteSpace(isolation) && !string.Equals(isolation, "inherit", StringComparison.OrdinalIgnoreCase))
            {
                tc.WorktreeIsolation ??= isolation;
            }
            tc.BackgroundTaskId ??= TryStr(rawIn, "task_id")
                ?? TryStr(rawIn, "taskId")
                ?? TryStr(rawIn, "TaskId")
                ?? TryStr(rawIn, "shell_id")
                ?? TryStr(rawIn, "shellId")
                ?? TryStr(rawIn, "bash_id")
                ?? TryStr(rawIn, "bashId");
            tc.PlanMarkdown ??= TryStr(rawIn, "plan");
            ExtractCodexSubagentMetadata(rawIn, tc);
        }
        if (tc.RawOutput is { ValueKind: JsonValueKind.Object } rawOut)
        {
            tc.Stdout ??= TryStr(rawOut, "stdout");
            tc.Stderr ??= TryStr(rawOut, "stderr");
            tc.ExitCode ??= TryInt(rawOut, "exitCode") ?? TryInt(rawOut, "exit_code");
            tc.BackgroundTaskId ??= TryStr(rawOut, "backgroundTaskId")
                ?? TryStr(rawOut, "task_id")
                ?? TryStr(rawOut, "taskId")
                ?? TryStr(rawOut, "shell_id")
                ?? TryStr(rawOut, "shellId")
                ?? TryStr(rawOut, "bash_id");
            if (TryBool(rawOut, "isBackground") == true || TryBool(rawOut, "background") == true)
            {
                tc.IsBackground = true;
            }
            var outputMeta = TryObj(rawOut, "metadata");
            tc.SubagentChildSessionId ??= TryStr(outputMeta, "sessionId")
                ?? TryStr(outputMeta, "session_id")
                ?? TryStr(outputMeta, "childSessionId")
                ?? (TryStr(outputMeta, "taskId") is { Length: > 0 } taskId && taskId.StartsWith("ses_", StringComparison.Ordinal) ? taskId : null)
                ?? TryStr(rawOut, "agent_id")
                ?? TryStr(rawOut, "agentId")
                ?? TryStr(rawOut, "agentThreadId")
                ?? TryStr(rawOut, "agent_thread_id")
                ?? TryStr(rawOut, "thread_id")
                ?? TryStr(rawOut, "threadId")
                ?? TryStr(rawOut, "subagentSessionId")
                ?? TryStr(rawOut, "childSessionId")
                ?? TryStr(rawOut, "sessionId")
                ?? TryStr(rawOut, "session_id");
            ExtractCodexSubagentMetadata(rawOut, tc);
        }

        // OpenCode also embeds the child session in the task output text: `to continue: task(task_id="ses_…")`.
        if (tc.SubagentChildSessionId is null)
        {
            var outputText = tc.Stdout ?? (tc.RawOutput is { ValueKind: JsonValueKind.Object } ro2 ? TryStr(ro2, "output") : null);
            if (!string.IsNullOrEmpty(outputText) && outputText.Contains("task_id=", StringComparison.Ordinal))
            {
                var match = EmbeddedTaskSessionIdRegex().Match(outputText);
                if (match.Success)
                {
                    tc.SubagentChildSessionId = match.Groups[1].Value;
                }
            }
        }

        var nameBeforeDialect = tc.Name;
        ClassifyToolSemantics(tc, inheritedName);
        dialect.NormalizeToolUpdate(tc);
        if (string.IsNullOrEmpty(tc.WorkflowAction)
            && !tc.IsSubagentLaunch
            && !string.IsNullOrWhiteSpace(tc.Name)
            && !string.Equals(tc.Name, nameBeforeDialect, StringComparison.Ordinal))
        {
            ClassifyToolSemantics(tc, inheritedName);
        }
        else if (tc.WorkflowAction == "task_create"
            && !string.Equals(tc.Status, "failed", StringComparison.OrdinalIgnoreCase)
            && (tc.WorkflowTasks.Count == 0 || string.IsNullOrWhiteSpace(tc.WorkflowTasks[0].Id)))
        {
            TryEnrichCreatedTaskFromOutput(tc);
        }
        ExtractExplicitImageFields(tc, inheritedKind, inheritedName);
        FinalizeDetachedToolPayloads(tc);
        return tc;
    }

    private static void ReadToolDiff(JsonElement block, List<AcpToolDiff> diffs)
    {
        if (TryArr(block, "changes") is { } changes)
        {
            var patch = TryObj(block, "patch");
            var gitPatch = TryStr(patch, "format") == "git_patch" ? TryStr(patch, "text") : null;
            List<(string Path, string? Operation)> parsedChanges = [];
            foreach (var change in changes.EnumerateArray())
            {
                if (TryStr(change, "path") is { Length: > 0 } path)
                {
                    parsedChanges.Add((path, TryStr(change, "operation")));
                }
            }

            var assignedPatches = new string?[parsedChanges.Count];
            if (gitPatch is not null && parsedChanges.Count > 0)
            {
                var sections = SplitGitPatchSections(gitPatch);
                if (sections.Count == 0)
                {
                    assignedPatches[0] = gitPatch;
                }
                else
                {
                    var matches = MatchGitPatchSectionsToChanges(sections, parsedChanges);
                    for (var sectionIndex = 0; sectionIndex < sections.Count; sectionIndex++)
                    {
                        if (matches[sectionIndex] is { } changeIndex)
                        {
                            assignedPatches[changeIndex] = sections[sectionIndex];
                        }
                    }
                }
            }

            for (var i = 0; i < parsedChanges.Count; i++)
            {
                diffs.Add(new AcpToolDiff
                {
                    Path = parsedChanges[i].Path,
                    GitPatch = assignedPatches[i],
                    Operation = parsedChanges[i].Operation,
                });
            }
        }
        else if (TryStr(block, "path") is { Length: > 0 } path)
        {
            diffs.Add(new AcpToolDiff { Path = path, OldText = TryStr(block, "oldText"), NewText = TryStr(block, "newText") ?? "" });
        }
    }

    private static List<string> SplitGitPatchSections(string patch)
    {
        List<int> starts = [];
        var lineStart = 0;
        while (lineStart < patch.Length)
        {
            if (patch.AsSpan(lineStart).StartsWith("diff --git ", StringComparison.Ordinal))
            {
                starts.Add(lineStart);
            }
            var newline = patch.IndexOf('\n', lineStart);
            if (newline < 0) break;
            lineStart = newline + 1;
        }
        if (starts.Count == 0) return [];

        List<string> sections = [with(capacity: starts.Count)];
        for (var i = 0; i < starts.Count; i++)
        {
            var start = i == 0 ? 0 : starts[i];
            var end = i + 1 < starts.Count ? starts[i + 1] : patch.Length;
            sections.Add(patch[start..end]);
        }
        return sections;
    }

    private static int?[] MatchGitPatchSectionsToChanges(
        IReadOnlyList<string> sections,
        IReadOnlyList<(string Path, string? Operation)> changes)
    {
        var candidates = sections.Select(ExtractGitPatchSectionPathCandidates).ToArray();
        var normalizedChanges = changes.Select(c => NormalizeGitChangePath(c.Path)).ToArray();
        var matches = new int?[sections.Count];
        var usedChanges = new bool[changes.Count];

        for (var priority = 0; priority < 5; priority++)
        {
            for (var sectionIndex = 0; sectionIndex < sections.Count; sectionIndex++)
            {
                if (matches[sectionIndex].HasValue) continue;
                foreach (var candidate in candidates[sectionIndex][priority])
                {
                    for (var changeIndex = 0; changeIndex < normalizedChanges.Length; changeIndex++)
                    {
                        if (usedChanges[changeIndex]) continue;
                        if (!string.Equals(normalizedChanges[changeIndex], candidate, StringComparison.Ordinal)) continue;
                        matches[sectionIndex] = changeIndex;
                        usedChanges[changeIndex] = true;
                        break;
                    }
                    if (matches[sectionIndex].HasValue) break;
                }
            }
        }

        List<(int MatchLength, int Priority, int SectionIndex, int ChangeIndex)> suffixMatches = [];
        for (var priority = 0; priority < 5; priority++)
        {
            for (var sectionIndex = 0; sectionIndex < sections.Count; sectionIndex++)
            {
                if (matches[sectionIndex].HasValue) continue;
                foreach (var candidate in candidates[sectionIndex][priority])
                {
                    for (var changeIndex = 0; changeIndex < normalizedChanges.Length; changeIndex++)
                    {
                        if (usedChanges[changeIndex]) continue;
                        var changePath = normalizedChanges[changeIndex];
                        if (!GitPatchPathsSuffixMatch(changePath, candidate)) continue;
                        suffixMatches.Add((Math.Min(changePath.Length, candidate.Length), priority, sectionIndex, changeIndex));
                    }
                }
            }
        }
        suffixMatches.Sort(static (a, b) =>
        {
            var cmp = b.MatchLength.CompareTo(a.MatchLength);
            if (cmp != 0) return cmp;
            cmp = a.Priority.CompareTo(b.Priority);
            if (cmp != 0) return cmp;
            cmp = a.SectionIndex.CompareTo(b.SectionIndex);
            return cmp != 0 ? cmp : a.ChangeIndex.CompareTo(b.ChangeIndex);
        });
        foreach (var (_, _, sectionIndex, changeIndex) in suffixMatches)
        {
            if (matches[sectionIndex].HasValue || usedChanges[changeIndex]) continue;
            matches[sectionIndex] = changeIndex;
            usedChanges[changeIndex] = true;
        }

        var nextChange = 0;
        for (var sectionIndex = 0; sectionIndex < sections.Count; sectionIndex++)
        {
            if (matches[sectionIndex].HasValue) continue;
            while (nextChange < usedChanges.Length && usedChanges[nextChange]) nextChange++;
            if (nextChange >= usedChanges.Length) break;
            matches[sectionIndex] = nextChange;
            usedChanges[nextChange] = true;
        }
        return matches;
    }

    private static bool GitPatchPathsSuffixMatch(string changePath, string patchPath)
    {
        if (changePath.Length == 0 || patchPath.Length == 0) return false;
        return changePath.EndsWith("/" + patchPath, StringComparison.Ordinal)
            || patchPath.EndsWith("/" + changePath, StringComparison.Ordinal);
    }

    private static List<List<string>> ExtractGitPatchSectionPathCandidates(string section)
    {
        List<List<string>> groups = [[], [], [], [], []];
        using var reader = new StringReader(section);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("@@", StringComparison.Ordinal)) break;
            if (line.StartsWith("rename to ", StringComparison.Ordinal))
            {
                AddGitPatchPath(groups[0], line["rename to ".Length..], stripDiffPrefix: false);
            }
            else if (line.StartsWith("copy to ", StringComparison.Ordinal))
            {
                AddGitPatchPath(groups[0], line["copy to ".Length..], stripDiffPrefix: false);
            }
            else if (line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                AddGitPatchPath(groups[1], line[4..]);
            }
            else if (line.StartsWith("--- ", StringComparison.Ordinal))
            {
                AddGitPatchPath(groups[2], line[4..]);
            }
            else if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                AddDiffGitHeaderPaths(groups[3], line);
            }
            else if (line.StartsWith("Binary files ", StringComparison.Ordinal))
            {
                AddBinaryHeaderPaths(groups[4], line);
            }
        }
        return groups;
    }

    private static void AddDiffGitHeaderPaths(List<string> group, string line)
    {
        var rest = line["diff --git ".Length..];
        if (rest.Length == 0) return;
        string? first = null;
        string? second = null;

        if (rest[0] == '"' && TryDecodeGitCQuotedPath(rest, out var quotedFirst, out var consumed))
        {
            first = quotedFirst;
            var position = consumed;
            while (position < rest.Length && char.IsWhiteSpace(rest[position])) position++;
            if (position < rest.Length)
            {
                second = rest[position..];
            }
        }
        else
        {
            var separator = -1;
            var search = 0;
            while (true)
            {
                var index = rest.IndexOf(" b/", search, StringComparison.Ordinal);
                if (index < 0) break;
                if (separator < 0) separator = index;
                var left = NormalizeGitPatchPath(rest[..index]);
                var right = NormalizeGitPatchPath(rest[(index + 1)..]);
                if (string.Equals(left, right, StringComparison.Ordinal))
                {
                    separator = index;
                    break;
                }
                search = index + 1;
            }
            if (separator >= 0)
            {
                first = rest[..separator];
                second = rest[(separator + 1)..];
            }
            else
            {
                var space = rest.IndexOf(' ', StringComparison.Ordinal);
                if (space > 0)
                {
                    first = rest[..space];
                    second = rest[(space + 1)..];
                }
            }
        }

        if (first is not null) AddGitPatchPath(group, first);
        if (second is not null) AddGitPatchPath(group, second);
    }

    private static void AddBinaryHeaderPaths(List<string> group, string line)
    {
        const string prefix = "Binary files ";
        const string suffix = " differ";
        if (!line.StartsWith(prefix, StringComparison.Ordinal) || !line.EndsWith(suffix, StringComparison.Ordinal)) return;
        var payload = line[prefix.Length..^suffix.Length];
        string? first = null;
        string? second = null;
        if (payload.StartsWith('"') && TryDecodeGitCQuotedPath(payload, out var quotedFirst, out var consumed))
        {
            first = quotedFirst;
            var remainder = payload[consumed..];
            if (remainder.StartsWith(" and ", StringComparison.Ordinal))
            {
                second = remainder[5..];
            }
        }
        else
        {
            var separator = payload.IndexOf(" and ", StringComparison.Ordinal);
            if (separator >= 0)
            {
                first = payload[..separator];
                second = payload[(separator + 5)..];
            }
        }
        if (first is not null) AddGitPatchPath(group, first);
        if (second is not null) AddGitPatchPath(group, second);
    }

    private static void AddGitPatchPath(List<string> group, string rawPath, bool stripDiffPrefix = true)
    {
        var path = NormalizeGitPatchPath(rawPath, stripDiffPrefix);
        if (path.Length == 0 || string.Equals(path, "/dev/null", StringComparison.Ordinal)) return;
        if (!group.Contains(path, StringComparer.Ordinal)) group.Add(path);
    }

    private static string NormalizeGitChangePath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        return normalized;
    }

    private static string NormalizeGitPatchPath(string rawPath, bool stripDiffPrefix = true)
    {
        var path = rawPath.Trim();
        if (path.StartsWith('"') && TryDecodeGitCQuotedPath(path, out var decoded, out _))
        {
            path = decoded;
        }
        path = path.Replace('\\', '/');
        if (stripDiffPrefix && (path.StartsWith("a/", StringComparison.Ordinal) || path.StartsWith("b/", StringComparison.Ordinal)))
        {
            path = path[2..];
        }
        while (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        return path;
    }

    private static bool TryDecodeGitCQuotedPath(string text, out string decoded, out int consumed)
    {
        decoded = "";
        consumed = 0;
        if (text.Length < 2 || text[0] != '"') return false;
        var bytes = new List<byte>(text.Length);
        Span<byte> utf8 = stackalloc byte[4];
        for (var i = 1; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '"')
            {
                consumed = i + 1;
                decoded = Encoding.UTF8.GetString(bytes.ToArray());
                return true;
            }
            if (ch != '\\')
            {
                var charLen = char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
                var written = Encoding.UTF8.GetBytes(text.AsSpan(i, charLen), utf8);
                for (var b = 0; b < written; b++) bytes.Add(utf8[b]);
                if (charLen == 2) i++;
                continue;
            }
            if (++i >= text.Length) break;
            var escaped = text[i];
            if (escaped is >= '0' and <= '7')
            {
                var value = 0;
                var digits = 0;
                while (digits < 3 && i < text.Length && text[i] is >= '0' and <= '7')
                {
                    value = value * 8 + text[i] - '0';
                    i++;
                    digits++;
                }
                i--;
                bytes.Add((byte)value);
                continue;
            }
            var mapped = escaped switch
            {
                'a' => '\a',
                'b' => '\b',
                'f' => '\f',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                'v' => '\v',
                '\\' => '\\',
                '"' => '"',
                _ => escaped,
            };
            bytes.AddRange(Encoding.UTF8.GetBytes(mapped.ToString()));
        }
        return false;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"task\(task_id=""(ses_[A-Za-z0-9]+)""")]
    private static partial System.Text.RegularExpressions.Regex EmbeddedTaskSessionIdRegex();

    private const int MaxClonedRawInputStringChars = 4096;

    private static readonly string[] ToolLocationInputPropertyNames =
    [
        "file_path", "path", "TargetFile", "AbsolutePath", "Path", "target_path", "destination",
    ];

    /// <summary>
    /// Detaches only small, still-needed <see cref="JsonElement"/> payloads before the source <see cref="JsonDocument"/>
    /// is disposed, dropping <see cref="AcpToolCallUpdate.Meta"/> and already-extracted large input/output blobs.
    /// </summary>
    private static void FinalizeDetachedToolPayloads(AcpToolCallUpdate tc)
    {
        // Meta is only consumed inside ParseToolCallUpdate / dialect.NormalizeToolUpdate.
        tc.Meta = null;

        // RawOutput is only consumed downstream as a fallback string when stdout/TextOutputs are empty.
        if (tc.RawOutput is { ValueKind: JsonValueKind.String } rawOutStr
            && string.IsNullOrEmpty(tc.Stdout)
            && tc.TextOutputs.Count == 0)
        {
            tc.RawOutput = rawOutStr.Clone();
        }
        else
        {
            tc.RawOutput = null;
        }

        if (tc.RawInput is not { ValueKind: JsonValueKind.Object } rawIn)
        {
            tc.RawInput = null;
            return;
        }

        // Preserve file path location before dropping any oversized rawInput (e.g. write_file with large content).
        if (tc.Locations.Count == 0 && tc.Diffs.Count == 0)
        {
            foreach (var prop in ToolLocationInputPropertyNames)
            {
                if (TryStr(rawIn, prop) is { Length: > 0 } locPath)
                {
                    tc.Locations.Add(new AcpToolLocation { Path = locPath });
                    break;
                }
            }
        }

        // Skip cloning RawInput when command/diffs are already materialized or when any property holds a large blob.
        if (!string.IsNullOrEmpty(tc.Command)
            || tc.Diffs.Count > 0
            || HasOversizedProperty(rawIn, MaxClonedRawInputStringChars))
        {
            tc.RawInput = null;
        }
        else
        {
            tc.RawInput = rawIn.Clone();
        }
    }

    private static bool HasOversizedProperty(JsonElement obj, int maxStringChars)
    {
        if (System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(obj).Length > maxStringChars)
        {
            return true;
        }
        var count = 0;
        foreach (var prop in obj.EnumerateObject())
        {
            if (++count > 24) return true;
            if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                return true;
            }
        }
        return false;
    }

    private static JsonElement? TryCloneBoundedRawInput(JsonElement obj, string prop)
    {
        if (TryProp(obj, prop) is not { } value
            || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }
        return System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(value).Length <= MaxClonedRawInputStringChars
            ? value.Clone()
            : null;
    }

    private static JsonElement? TryProp(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var value)
            && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? value
            : null;

    // Agents disagree on casing here (Claude Code "Task" vs OpenCode "task"), so the head-word gate is case-insensitive.
    private static readonly HashSet<string> WorkflowToolHeadNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Agent", "Task", "TodoWrite", "TaskCreate", "TaskUpdate", "EnterPlanMode", "ExitPlanMode",
        "TaskOutput", "BashOutput", "TaskStop", "KillShell", "Bash",
        "invoke_subagent", "update_steps", "manage_subagents", "manage_task",
        "invoke_agent", "delegate_to_agent", "write_todos",
        "tracker_create_task", "tracker_update_task", "tracker_get_task",
        "tracker_list_tasks", "tracker_add_dependency", "tracker_visualize",
        "enter_plan_mode", "exit_plan_mode",
        "plan_enter", "plan_exit", "EnterSpecMode", "ExitSpecMode", "enter_spec_mode", "exit_spec_mode", "plan_mode_respond",
        "todo", "todo_write", "update_todo", "update_todos", "update_todo_list", "todo_list", "manage_todo_list",
        "SetTodoList", "set_todo_list", "todo__write", "todo__todo_write", "focus_chain", "task_tracker", "update_plan",
        "create_task", "add_task", "update_task", "complete_task", "delete_task",
        "subagent", "use_subagent", "spawn_subagent", "create_subagent", "run_subagent", "call_subagent",
        "launch_subagent", "start_subagent", "subagent_run", "delegate", "summon__delegate",
        "delegate_task", "delegate_task_async", "subagent__execute_task", "dynamic_task__create_task",
        "new_task", "sessions_spawn", "read_agent",
        "spawnAgent", "spawn_agent", "wait_agent", "waitAgent", "sendInput", "send_input",
        "followupTask", "followup_task", "closeAgent", "close_agent",
        "interruptAgent", "interrupt_agent", "resumeAgent", "resume_agent",
        "collab_agent_tool_call", "collabAgentToolCall", "listAgents", "list_agents",
        "image_generation", "image_gen", "generate_image", "create_image", "text_to_image",
    };

    private static readonly HashSet<string> DelegatedSubagentToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "invoke_agent", "delegate_to_agent",
        "subagent", "use_subagent", "spawn_subagent", "create_subagent", "run_subagent", "call_subagent",
        "launch_subagent", "start_subagent", "subagent_run",
        "delegate", "summon__delegate", "delegate_task", "delegate_task_async",
        "subagent__execute_task", "dynamic_task__create_task",
        "new_task", "sessions_spawn",
    };

    private static readonly HashSet<string> TodoWorkflowToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "TodoWrite", "write_todos", "todo_write", "todo", "update_todo", "update_todos",
        "update_todo_list", "todo_list", "manage_todo_list",
        "SetTodoList", "set_todo_list", "todo__write", "todo__todo_write",
        "focus_chain", "task_tracker", "update_plan", "update_steps",
    };

    private static readonly HashSet<string> EnterPlanToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "EnterPlanMode", "enter_plan_mode", "plan_enter", "EnterSpecMode", "enter_spec_mode",
    };

    private static readonly HashSet<string> ExitPlanToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ExitPlanMode", "exit_plan_mode", "plan_exit", "ExitSpecMode", "exit_spec_mode",
    };

    private static readonly HashSet<string> TaskCreateToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "TaskCreate", "tracker_create_task", "create_task", "add_task",
    };

    private static readonly HashSet<string> TaskUpdateToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "TaskUpdate", "tracker_update_task", "update_task", "complete_task", "delete_task",
    };

    internal static void ClassifyToolSemantics(AcpToolCallUpdate tc, string? inheritedName = null)
    {
        var toolName = tc.Name;
        if (string.IsNullOrWhiteSpace(toolName) && !string.IsNullOrWhiteSpace(tc.Title))
        {
            var trimmed = tc.Title.Trim();
            if (trimmed.StartsWith("Run ", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[4..].TrimStart();
            }
            var sep = trimmed.IndexOfAny([':', '(', ' ']);
            var head = sep > 0 ? trimmed[..sep] : trimmed;
            if (WorkflowToolHeadNames.Contains(head))
            {
                toolName = head;
                tc.Name ??= head;
            }
        }
        if (string.IsNullOrWhiteSpace(toolName) && !string.IsNullOrWhiteSpace(inheritedName))
        {
            toolName = inheritedName;
        }
        if ((string.Equals(toolName, "collab_agent_tool_call", StringComparison.OrdinalIgnoreCase)
                || string.Equals(toolName, "collabAgentToolCall", StringComparison.OrdinalIgnoreCase))
            && tc.RawInput is { ValueKind: JsonValueKind.Object } collabIn
            && (TryStr(collabIn, "tool") ?? TryStr(collabIn, "action")) is { Length: > 0 } innerTool)
        {
            toolName = innerTool;
            tc.Name = innerTool;
        }

        if (string.Equals(tc.Status, "generating", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tc.Status, "running", StringComparison.OrdinalIgnoreCase))
        {
            tc.Status = "in_progress";
        }

        if (IsImageGenerationTool(toolName, tc.Kind, tc.Title))
        {
            tc.IsImageGeneration = true;
            if (string.IsNullOrWhiteSpace(tc.Kind)
                || string.Equals(tc.Kind, "other", StringComparison.OrdinalIgnoreCase)
                || string.Equals(tc.Kind, "image_generation", StringComparison.OrdinalIgnoreCase))
            {
                tc.Kind = "image";
            }
        }

        ExtractImageGenerationMetadata(tc);

        if (string.Equals(toolName, "invoke_subagent", StringComparison.OrdinalIgnoreCase))
        {
            tc.IsSubagentLaunch = true;
            tc.IsBackground = true;
            tc.SubagentRunsAsynchronously = true;
            tc.SubagentType ??= "self";
            if (tc.RawInput is { ValueKind: JsonValueKind.Object } ri)
            {
                tc.Description ??= TryStr(ri, "Role") ?? TryStr(ri, "role");
                tc.SubagentPrompt ??= TryStr(ri, "Prompt") ?? TryStr(ri, "prompt");
                if (string.IsNullOrWhiteSpace(tc.Description) && tc.SubagentPrompt is { Length: > 0 } prompt)
                {
                    var firstLine = prompt.Replace("\r\n", "\n")
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(firstLine))
                    {
                        tc.Description = firstLine.Length > 100 ? firstLine[..100] + "…" : firstLine;
                    }
                }
            }
        }
        else if (string.Equals(toolName, "spawnAgent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "spawn_agent", StringComparison.OrdinalIgnoreCase))
        {
            tc.IsSubagentLaunch = true;
            tc.IsBackground = true;
            tc.SubagentRunsAsynchronously = true;
            if (tc.RawInput is { ValueKind: JsonValueKind.Object } ri)
            {
                tc.SubagentType ??= TryStr(ri, "role") ?? TryStr(ri, "agent_type") ?? TryStr(ri, "agentType");
                tc.SubagentPrompt ??= TryStr(ri, "prompt") ?? TryStr(ri, "Prompt") ?? TryStr(ri, "message") ?? TryStr(ri, "input");
                tc.Description ??= TryStr(ri, "nickname") ?? TryStr(ri, "name") ?? TryStr(ri, "title");
                if (string.IsNullOrWhiteSpace(tc.Description) && tc.SubagentPrompt is { Length: > 0 } prompt)
                {
                    tc.Description = FirstLineTruncated(prompt, 100);
                }
            }
            tc.SubagentType ??= "subagent";
        }
        else if (string.Equals(toolName, "wait_agent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "waitAgent", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(toolName, "wait", StringComparison.OrdinalIgnoreCase) && HasCodexSubagentContext(tc)))
        {
            tc.WorkflowAction = "subagent_wait";
            ExtractCodexTargetIdsFromInput(tc);
        }
        else if (string.Equals(toolName, "sendInput", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "send_input", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "followupTask", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "followup_task", StringComparison.OrdinalIgnoreCase)
            || ((string.Equals(toolName, "sendMessage", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(toolName, "send_message", StringComparison.OrdinalIgnoreCase))
                && HasCodexSubagentContext(tc)))
        {
            tc.WorkflowAction = "subagent_interact";
            if (tc.RawInput is { ValueKind: JsonValueKind.Object } ri)
            {
                tc.SubagentPrompt ??= TryStr(ri, "prompt") ?? TryStr(ri, "message") ?? TryStr(ri, "input");
            }
            ExtractCodexTargetIdsFromInput(tc);
        }
        else if (string.Equals(toolName, "closeAgent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "close_agent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "interruptAgent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "interrupt_agent", StringComparison.OrdinalIgnoreCase))
        {
            tc.WorkflowAction = "subagent_stop";
            ExtractCodexTargetIdsFromInput(tc);
        }
        else if (string.Equals(toolName, "resumeAgent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "resume_agent", StringComparison.OrdinalIgnoreCase))
        {
            tc.WorkflowAction = "subagent_resume";
            ExtractCodexTargetIdsFromInput(tc);
        }
        else if ((string.Equals(toolName, "listAgents", StringComparison.OrdinalIgnoreCase)
                || string.Equals(toolName, "list_agents", StringComparison.OrdinalIgnoreCase))
            && HasCodexSubagentContext(tc))
        {
            tc.WorkflowAction = "subagent_list";
        }
        else if (string.Equals(toolName, "read_agent", StringComparison.OrdinalIgnoreCase))
        {
            tc.WorkflowAction = "subagent_wait";
            ExtractCodexTargetIdsFromInput(tc);
            if (tc.RawInput is { ValueKind: JsonValueKind.Object } ri)
            {
                AddUniqueTargetSubagentId(tc, TryId(ri, "agent_id") ?? TryId(ri, "agentId") ?? TryId(ri, "id"));
            }
        }
        else if ((toolName is not null && DelegatedSubagentToolNames.Contains(toolName))
            || string.Equals(tc.Kind, "subagent", StringComparison.OrdinalIgnoreCase))
        {
            tc.IsSubagentLaunch = true;
            if (string.Equals(toolName, "delegate_task_async", StringComparison.OrdinalIgnoreCase))
            {
                tc.IsBackground = true;
                tc.SubagentRunsAsynchronously = true;
            }
            ApplySubagentInputMetadata(tc, defaultType: "subagent");
        }
        else if (string.Equals(toolName, "Agent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "Task", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(tc.SubagentType))
        {
            tc.IsSubagentLaunch = true;
            ApplySubagentInputMetadata(tc, defaultType: "general-purpose");
        }
        else if (toolName is not null && EnterPlanToolNames.Contains(toolName))
        {
            tc.WorkflowAction = "enter_plan";
        }
        else if (string.Equals(toolName, "plan_mode_respond", StringComparison.OrdinalIgnoreCase))
        {
            tc.WorkflowAction = "enter_plan";
            if (tc.RawInput is { ValueKind: JsonValueKind.Object } ri)
            {
                tc.PlanMarkdown ??= TryStr(ri, "response") ?? TryStr(ri, "plan") ?? TryStr(ri, "markdown");
                if (tc.WorkflowTasks.Count == 0 && TryStr(ri, "task_progress") is { Length: > 0 } progress)
                {
                    tc.WorkflowTasks = ParseMarkdownChecklistEntries(progress);
                }
            }
        }
        else if (toolName is not null && ExitPlanToolNames.Contains(toolName))
        {
            tc.WorkflowAction = "exit_plan";
            if (tc.RawInput is { ValueKind: JsonValueKind.Object } ri)
            {
                tc.PlanMarkdown ??= TryStr(ri, "plan")
                    ?? TryStr(ri, "spec")
                    ?? TryStr(ri, "markdown")
                    ?? TryStr(ri, "content");
                var planPath = TryStr(ri, "plan_file")
                    ?? TryStr(ri, "planPath")
                    ?? TryStr(ri, "spec_file")
                    ?? TryStr(ri, "specPath")
                    ?? TryStr(ri, "file_path")
                    ?? TryStr(ri, "path");
                if (!string.IsNullOrWhiteSpace(planPath)
                    && !tc.Locations.Any(l => string.Equals(l.Path, planPath, StringComparison.Ordinal)))
                {
                    tc.Locations.Add(new AcpToolLocation { Path = planPath });
                }
            }
        }
        else if (toolName is not null && TodoWorkflowToolNames.Contains(toolName))
        {
            if (tc.RawInput is { ValueKind: JsonValueKind.Object } ri)
            {
                if (TryExtractTodoWorkflowEntries(ri, out var entries, out var isExplicitClear, out var isReadOnly))
                {
                    if (isExplicitClear)
                    {
                        tc.WorkflowAction = "todo_clear";
                    }
                    else if (!isReadOnly)
                    {
                        tc.WorkflowAction = "todo_write";
                        tc.WorkflowTasks = entries;
                    }
                }
                else
                {
                    // Query-only call (e.g. Kimi SetTodoList without `todos`, or todo_list load/view):
                    // keep WorkflowAction unset so existing tasks aren't wiped.
                    if (string.Equals(toolName, "TodoWrite", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(toolName, "write_todos", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(toolName, "update_steps", StringComparison.OrdinalIgnoreCase))
                    {
                        tc.WorkflowAction = "todo_write";
                    }
                }
            }
            else if (string.Equals(toolName, "TodoWrite", StringComparison.OrdinalIgnoreCase)
                || string.Equals(toolName, "write_todos", StringComparison.OrdinalIgnoreCase)
                || string.Equals(toolName, "update_steps", StringComparison.OrdinalIgnoreCase))
            {
                tc.WorkflowAction = "todo_write";
            }
        }
        else if (string.Equals(toolName, "manage_subagents", StringComparison.OrdinalIgnoreCase))
        {
            if (tc.RawInput is { ValueKind: JsonValueKind.Object } ri)
            {
                var action = TryStr(ri, "Action") ?? TryStr(ri, "action");
                if (string.Equals(action, "kill_all", StringComparison.OrdinalIgnoreCase))
                {
                    tc.WorkflowAction = "subagent_stop_all";
                }
                else if (string.Equals(action, "kill", StringComparison.OrdinalIgnoreCase))
                {
                    tc.WorkflowAction = "subagent_stop";
                    if (TryArr(ri, "ConversationIds") is { } ids)
                    {
                        foreach (var idEl in ids.EnumerateArray())
                        {
                            if (idEl.ValueKind == JsonValueKind.String && idEl.GetString() is { Length: > 0 } id)
                            {
                                tc.TargetSubagentIds.Add(id);
                            }
                        }
                    }
                }
            }
        }
        else if (string.Equals(toolName, "manage_task", StringComparison.OrdinalIgnoreCase))
        {
            if (tc.RawInput is { ValueKind: JsonValueKind.Object } ri)
            {
                var action = TryStr(ri, "Action") ?? TryStr(ri, "action");
                if (string.Equals(action, "status", StringComparison.OrdinalIgnoreCase))
                {
                    tc.WorkflowAction = "background_output";
                }
                else if (string.Equals(action, "kill", StringComparison.OrdinalIgnoreCase))
                {
                    tc.WorkflowAction = "background_stop";
                }
            }
        }
        else if (toolName is not null && TaskCreateToolNames.Contains(toolName))
        {
            tc.WorkflowAction = "task_create";
            var ri = tc.RawInput is { ValueKind: JsonValueKind.Object } rawInObj ? rawInObj : (JsonElement?)null;
            var inputId = ri is not null
                ? TryId(ri, "taskId") ?? TryId(ri, "task_id") ?? TryId(ri, "id")
                : null;
            var outputInfo = string.Equals(tc.Status, "failed", StringComparison.OrdinalIgnoreCase)
                ? null
                : TryExtractCreatedTaskInfo(tc);
            var resolvedId = outputInfo?.Id ?? inputId;
            var subject = ri is not null
                ? TryStr(ri, "subject") ?? TryStr(ri, "content") ?? TryStr(ri, "title") ?? TryStr(ri, "text") ?? TryStr(ri, "description")
                : null;
            subject ??= outputInfo?.Subject;
            var status = ri is not null
                ? NormalizeTaskStatus(TryStr(ri, "status")) ?? (!string.IsNullOrWhiteSpace(subject) ? "pending" : "")
                : "";
            if (!string.IsNullOrWhiteSpace(subject) || !string.IsNullOrWhiteSpace(resolvedId))
            {
                tc.WorkflowTasks =
                [
                    new AcpPlanEntry
                    {
                        Id = resolvedId,
                        Content = subject ?? "",
                        ActiveForm = ri is not null ? TryStr(ri, "activeForm") : null,
                        Status = status,
                        Owner = ri is not null ? TryStr(ri, "owner") : null,
                    },
                ];
            }
        }
        else if (toolName is not null && TaskUpdateToolNames.Contains(toolName))
        {
            tc.WorkflowAction = "task_update";
            if (tc.RawInput is { ValueKind: JsonValueKind.Object } ri)
            {
                var defaultStatus = string.Equals(toolName, "complete_task", StringComparison.OrdinalIgnoreCase)
                    ? "completed"
                    : string.Equals(toolName, "delete_task", StringComparison.OrdinalIgnoreCase)
                        ? "deleted"
                        : "";
                var entry = new AcpPlanEntry
                {
                    Id = TryId(ri, "taskId") ?? TryId(ri, "task_id") ?? TryId(ri, "id"),
                    Content = TryStr(ri, "subject") ?? TryStr(ri, "content") ?? TryStr(ri, "title") ?? TryStr(ri, "text") ?? "",
                    ActiveForm = TryStr(ri, "activeForm"),
                    Status = NormalizeTaskStatus(TryStr(ri, "status"))
                        ?? (TryBool(ri, "completed") == true ? "completed" : defaultStatus),
                    Owner = TryStr(ri, "owner"),
                };
                if ((TryArr(ri, "addBlockedBy") ?? TryArr(ri, "dependencies")) is { } deps)
                {
                    foreach (var d in deps.EnumerateArray())
                    {
                        var depId = NormalizeTaskId(d.ValueKind == JsonValueKind.String ? d.GetString() : d.GetRawText());
                        if (!string.IsNullOrWhiteSpace(depId)) entry.BlockedBy.Add(depId);
                    }
                }
                if (!string.IsNullOrWhiteSpace(entry.Id) || !string.IsNullOrWhiteSpace(entry.Content))
                {
                    tc.WorkflowTasks = [entry];
                }
            }
        }
        else if (string.Equals(toolName, "tracker_get_task", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "tracker_list_tasks", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "tracker_add_dependency", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "tracker_visualize", StringComparison.OrdinalIgnoreCase))
        {
            tc.WorkflowAction = "tracker_sync";
        }
        else if (string.Equals(toolName, "TaskOutput", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "BashOutput", StringComparison.OrdinalIgnoreCase))
        {
            tc.WorkflowAction = "background_output";
        }
        else if (string.Equals(toolName, "TaskStop", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "KillShell", StringComparison.OrdinalIgnoreCase))
        {
            tc.WorkflowAction = "background_stop";
        }

        if (tc.IsBackground && string.IsNullOrWhiteSpace(tc.BackgroundTaskId))
        {
            var probe = tc.Stdout ?? tc.TextOutputs.FirstOrDefault()
                ?? (tc.RawOutput is { ValueKind: JsonValueKind.String } rs ? rs.GetString() : null);
            if (!string.IsNullOrEmpty(probe))
            {
                var idx = probe.IndexOf("ID:", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    var tail = probe[(idx + 3)..].TrimStart();
                    var len = 0;
                    while (len < tail.Length && (char.IsLetterOrDigit(tail[len]) || tail[len] is '-' or '_')) len++;
                    if (len > 0) tc.BackgroundTaskId = tail[..len];
                }
            }
        }
    }

    public static AcpPermissionRequest? ParsePermissionRequest(JsonElement? parameters, string requestId, IAcpDialect dialect, bool v2 = false)
    {
        if (parameters is not { ValueKind: JsonValueKind.Object } obj) return null;
        var sessionId = TryStr(obj, "sessionId") ?? "";
        var tool = TryObj(obj, "toolCall");
        if (v2)
        {
            var subject = TryObj(obj, "subject");
            tool = TryStr(subject, "type") == "tool_call" ? TryObj(subject, "toolCall") : null;
        }
        var tc = tool is { } call
            ? ParseToolCallUpdate(call, dialect)
            : new AcpToolCallUpdate();
        if (v2)
        {
            tc.Title ??= TryStr(obj, "title");
            if (tool is { } subjectTool && tc.RawInput is null)
            {
                tc.RawInput = TryCloneBoundedRawInput(subjectTool, "rawInput")
                    ?? TryCloneBoundedRawInput(subjectTool, "args");
            }
        }
        List<AcpPermissionOption> options = TryArr(obj, "options") is { } opts
            ? [with(capacity: opts.GetArrayLength())]
            : [];
        if (TryArr(obj, "options") is { } optsArr)
        {
            foreach (var o in optsArr.EnumerateArray())
            {
                if (o.ValueKind != JsonValueKind.Object) continue;
                var id = TryStr(o, "optionId");
                if (string.IsNullOrEmpty(id)) continue;
                var kind = TryStr(o, "kind") ?? "allow_once";
                var name = TryStr(o, "name");
                // Goose and similar CLIs sometimes echo raw kind ids like "allow_once" as name.
                if (string.IsNullOrEmpty(name) || name == id)
                {
                    name = kind switch
                    {
                        "allow_once" => "Allow",
                        "allow_always" => "Always allow",
                        "reject_once" => "Deny",
                        "reject_always" => "Always deny",
                        _ => name ?? id,
                    };
                }
                options.Add(new AcpPermissionOption
                {
                    OptionId = id,
                    Name = name,
                    Kind = kind,
                    Meta = TryClone(o, "_meta"),
                });
            }
        }
        if (options.Count == 0) return null;
        return new AcpPermissionRequest
        {
            RequestId = requestId,
            SessionId = sessionId,
            ToolCall = tc,
            Options = options,
            ActionDetail = v2 ? TryStr(obj, "description") : null,
            RequireManualApproval = v2 && string.IsNullOrWhiteSpace(tc.ToolCallId),
        };
    }

    /// <summary>Parses standard ACP <c>elicitation/create</c> (<c>mode == "form"</c>) into an interactive question card.</summary>
    public static AcpQuestionRequest? ParseFormElicitation(JsonElement? parameters, string requestId)
    {
        if (parameters is not { ValueKind: JsonValueKind.Object } obj) return null;
        var mode = TryStr(obj, "mode");
        if (mode is not null && !string.Equals(mode, "form", StringComparison.OrdinalIgnoreCase)) return null;

        var message = TryStr(obj, "message") ?? "The agent needs your input";
        var elicitationId = TryStr(obj, "elicitationId");
        var questions = new List<AcpQuestionItem>();

        if (TryObj(obj, "requestedSchema") is { } schema && TryObj(schema, "properties") is { } props)
        {
            HashSet<string> requiredSet = [with(StringComparer.Ordinal)];
            if (TryArr(schema, "required") is { } reqArr)
            {
                foreach (var r in reqArr.EnumerateArray())
                {
                    if (r.ValueKind == JsonValueKind.String && r.GetString() is { Length: > 0 } rName)
                    {
                        requiredSet.Add(rName);
                    }
                }
            }

            foreach (var prop in props.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                var title = TryStr(prop.Value, "title") ?? TryStr(prop.Value, "description") ?? prop.Name;
                var type = TryStr(prop.Value, "type") ?? "string";
                var hasEnumOrOneOf = prop.Value.TryGetProperty("enum", out _) || prop.Value.TryGetProperty("oneOf", out _);
                string? defaultValue = null;
                if (prop.Value.TryGetProperty("default", out var defEl) && defEl.ValueKind != JsonValueKind.Null)
                {
                    defaultValue = defEl.ValueKind == JsonValueKind.String ? defEl.GetString() : defEl.GetRawText();
                }

                var item = new AcpQuestionItem
                {
                    Id = prop.Name,
                    Prompt = title,
                    ValueType = type,
                    Required = requiredSet.Contains(prop.Name),
                    DefaultValue = defaultValue,
                    Minimum = TryDouble(prop.Value, "minimum"),
                    Maximum = TryDouble(prop.Value, "maximum"),
                    MinLength = TryInt(prop.Value, "minLength"),
                    MaxLength = TryInt(prop.Value, "maxLength"),
                    Format = TryStr(prop.Value, "format"),
                    MultiSelect = type == "array",
                    AllowFreeText = (type is "string" or "number" or "integer") && !hasEnumOrOneOf,
                };

                ReadSchemaEnumOptions(prop.Value, item.Options);
                if (type == "array" && TryObj(prop.Value, "items") is { } arrItems)
                {
                    ReadSchemaEnumOptions(arrItems, item.Options);
                }
                var isCodexOther = TryObj(prop.Value, "_meta") is { } meta
                    && TryObj(meta, "codex") is { } codexMeta
                    && TryBool(codexMeta, "isOther") == true;
                if (isCodexOther
                    && item.Options.Count > 0
                    && !item.MultiSelect
                    && !item.Options.Any(o =>
                        string.Equals(o.Id, CodexUserInputOtherOption, StringComparison.Ordinal)
                        || string.Equals(o.Label, CodexUserInputOtherOption, StringComparison.Ordinal)))
                {
                    item.Options.Add(new AcpQuestionOption
                    {
                        Id = CodexUserInputOtherOption,
                        Label = CodexUserInputOtherOption,
                        Description = CodexUserInputOtherDescription,
                    });
                }
                if (type == "boolean" && item.Options.Count == 0)
                {
                    item.Options.Add(new AcpQuestionOption { Id = "true", Label = "Yes" });
                    item.Options.Add(new AcpQuestionOption { Id = "false", Label = "No" });
                }
                questions.Add(item);
            }
        }

        if (questions.Count == 0)
        {
            questions.Add(new AcpQuestionItem
            {
                Id = "answer",
                Prompt = message,
                ValueType = "string",
                AllowFreeText = true,
            });
        }

        return new AcpQuestionRequest
        {
            RequestId = requestId,
            ElicitationId = elicitationId,
            Title = message,
            Questions = questions,
        };
    }

    /// <summary>Parses standard ACP <c>elicitation/create</c> (<c>mode == "url"</c>) into an out-of-band URL authorization request.</summary>
    public static AcpUrlElicitationRequest? ParseUrlElicitation(JsonElement? parameters, string requestId)
    {
        if (parameters is not { ValueKind: JsonValueKind.Object } obj) return null;
        if (!string.Equals(TryStr(obj, "mode"), "url", StringComparison.OrdinalIgnoreCase)) return null;
        var url = TryStr(obj, "url");
        if (string.IsNullOrWhiteSpace(url)) return null;
        return new AcpUrlElicitationRequest
        {
            RequestId = requestId,
            ElicitationId = TryStr(obj, "elicitationId") ?? requestId,
            SessionId = TryStr(obj, "sessionId"),
            Message = TryStr(obj, "message") ?? "Authorization required",
            Url = url.Trim(),
        };
    }

    public static JsonNode BuildUrlElicitationReply(AcpElicitationAction action) => new JsonObject
    {
        ["action"] = action switch
        {
            AcpElicitationAction.Accept => "accept",
            AcpElicitationAction.Decline => "decline",
            _ => "cancel",
        },
    };

    public static JsonNode BuildFormElicitationReply(
        AcpQuestionRequest request,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? answers) =>
        BuildFormElicitationReply(
            request,
            answers is null
                ? new AcpFormElicitationResponse(AcpElicitationAction.Cancel)
                : new AcpFormElicitationResponse(AcpElicitationAction.Accept, answers));

    public static JsonNode BuildFormElicitationReply(
        AcpQuestionRequest request,
        AcpFormElicitationResponse response)
    {
        if (response.Action != AcpElicitationAction.Accept || response.Answers is null)
        {
            return new JsonObject
            {
                ["action"] = response.Action == AcpElicitationAction.Decline ? "decline" : "cancel",
            };
        }
        var answers = response.Answers;
        var content = new JsonObject();
        foreach (var q in request.Questions)
        {
            if (!answers.TryGetValue(q.Id, out var vals) || vals.Count == 0) continue;
            if (q.MultiSelect)
            {
                var arr = new JsonArray();
                foreach (var v in vals) arr.Add((JsonNode)JsonValue.Create(v));
                content[q.Id] = arr;
            }
            else if (string.Equals(q.ValueType, "boolean", StringComparison.OrdinalIgnoreCase)
                || (q.Options.Count == 2 && q.Options[0].Id == "true" && q.Options[1].Id == "false"))
            {
                content[q.Id] = string.Equals(vals[0], "true", StringComparison.OrdinalIgnoreCase);
            }
            else if (string.Equals(q.ValueType, "integer", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(vals[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
            {
                content[q.Id] = intVal;
            }
            else if (string.Equals(q.ValueType, "number", StringComparison.OrdinalIgnoreCase)
                && double.TryParse(vals[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var dblVal))
            {
                content[q.Id] = dblVal;
            }
            else
            {
                content[q.Id] = vals[0];
            }
        }
        return new JsonObject
        {
            ["action"] = "accept",
            ["content"] = content,
        };
    }

    public static JsonArray SerializeMcpServers(
        IReadOnlyList<AcpMcpServerConfig>? servers,
        AcpMcpCapabilities? agentCaps,
        int protocolVersion) =>
        SerializeMcpServersWithReport(servers, agentCaps, protocolVersion).Serialized;

    public static (JsonArray Serialized, List<AcpMcpAttachmentStatus> Report) SerializeMcpServersWithReport(
        IReadOnlyList<AcpMcpServerConfig>? servers,
        AcpMcpCapabilities? agentCaps,
        int protocolVersion)
    {
        var arr = new JsonArray();
        var report = new List<AcpMcpAttachmentStatus>();
        if (servers is not { Count: > 0 }) return (arr, report);
        var caps = agentCaps ?? new AcpMcpCapabilities();
        var includeStdioType = protocolVersion >= 2;
        HashSet<string> seenNames = [with(StringComparer.OrdinalIgnoreCase)];

        static bool IsValidHttpUrl(string? url, out string normalized)
        {
            normalized = "";
            if (string.IsNullOrWhiteSpace(url)) return false;
            var trimmed = url.Trim();
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return false;
            }
            normalized = trimmed;
            return true;
        }

        static JsonObject BuildStdioEntry(string name, string command, AcpMcpServerConfig srv, bool includeType)
        {
            var argsArr = new JsonArray();
            if (srv.Args is { Count: > 0 })
            {
                foreach (var a in srv.Args)
                {
                    if (a is not null)
                    {
                        argsArr.Add((JsonNode)JsonValue.Create(a));
                    }
                }
            }
            var envArr = new JsonArray();
            if (srv.Env is { Count: > 0 })
            {
                foreach (var (k, v) in srv.Env)
                {
                    if (!string.IsNullOrWhiteSpace(k))
                    {
                        envArr.Add((JsonNode)new JsonObject { ["name"] = k.Trim(), ["value"] = v ?? "" });
                    }
                }
            }
            var entry = new JsonObject();
            if (includeType)
            {
                entry["type"] = "stdio";
            }
            entry["name"] = name;
            entry["command"] = command;
            entry["args"] = argsArr;
            entry["env"] = envArr;
            return entry;
        }

        foreach (var srv in servers)
        {
            if (srv is null || !srv.Enabled || string.IsNullOrWhiteSpace(srv.Name)) continue;
            var name = srv.Name.Trim();
            var command = string.IsNullOrWhiteSpace(srv.Command) ? null : srv.Command.Trim();
            var requestedTransport = string.IsNullOrWhiteSpace(srv.Transport) ? "stdio" : srv.Transport.Trim().ToLowerInvariant();
            var transport = requestedTransport;
            if (transport == "auto")
            {
                // Prefer direct HTTP when the agent advertises HTTP MCP support (zero extra subprocess);
                // otherwise fall back to the bundled stdio bridge command if configured.
                if (caps.Http && IsValidHttpUrl(srv.Url, out _))
                {
                    transport = "http";
                }
                else if (command is not null)
                {
                    transport = "stdio";
                }
                else
                {
                    if (seenNames.Add(name))
                    {
                        var reason = !caps.Http && IsValidHttpUrl(srv.Url, out _)
                            ? "Agent does not advertise HTTP MCP support and no stdio fallback command is configured."
                            : "Missing valid HTTP URL or stdio fallback command.";
                        var state = !caps.Http && IsValidHttpUrl(srv.Url, out _)
                            ? AcpMcpAttachmentState.SkippedUnsupportedTransport
                            : AcpMcpAttachmentState.SkippedInvalidConfig;
                        report.Add(new AcpMcpAttachmentStatus(name, requestedTransport, null, state, reason));
                    }
                    continue;
                }
            }
            if (transport == "stdio")
            {
                if (!seenNames.Add(name)) continue;
                if (command is null)
                {
                    report.Add(new AcpMcpAttachmentStatus(name, requestedTransport, null, AcpMcpAttachmentState.SkippedInvalidConfig, "Missing stdio command."));
                    continue;
                }
                arr.Add((JsonNode)BuildStdioEntry(name, command, srv, includeStdioType));
                report.Add(new AcpMcpAttachmentStatus(name, requestedTransport, "stdio", AcpMcpAttachmentState.Loaded));
            }
            else if ((transport == "http" && caps.Http) || (transport == "sse" && caps.Sse))
            {
                if (!seenNames.Add(name)) continue;
                if (!IsValidHttpUrl(srv.Url, out var url))
                {
                    report.Add(new AcpMcpAttachmentStatus(name, requestedTransport, null, AcpMcpAttachmentState.SkippedInvalidConfig, "Invalid HTTP(S) endpoint URL."));
                    continue;
                }
                var hdrArr = new JsonArray();
                if (srv.Headers is { Count: > 0 })
                {
                    foreach (var (k, v) in srv.Headers)
                    {
                        if (!string.IsNullOrWhiteSpace(k))
                        {
                            hdrArr.Add((JsonNode)new JsonObject { ["name"] = k.Trim(), ["value"] = v ?? "" });
                        }
                    }
                }
                arr.Add((JsonNode)new JsonObject
                {
                    ["type"] = transport,
                    ["name"] = name,
                    ["url"] = url,
                    ["headers"] = hdrArr,
                });
                report.Add(new AcpMcpAttachmentStatus(name, requestedTransport, transport, AcpMcpAttachmentState.Loaded));
            }
            else if (transport == "http" && !caps.Http && command is not null)
            {
                if (!seenNames.Add(name)) continue;
                arr.Add((JsonNode)BuildStdioEntry(name, command, srv, includeStdioType));
                report.Add(new AcpMcpAttachmentStatus(name, requestedTransport, "stdio", AcpMcpAttachmentState.Loaded));
            }
            else if (transport is "http" or "sse")
            {
                if (!seenNames.Add(name)) continue;
                var label = transport.ToUpperInvariant();
                report.Add(new AcpMcpAttachmentStatus(
                    name,
                    requestedTransport,
                    null,
                    AcpMcpAttachmentState.SkippedUnsupportedTransport,
                    $"Agent does not advertise {label} MCP support."));
            }
            else
            {
                if (!seenNames.Add(name)) continue;
                report.Add(new AcpMcpAttachmentStatus(
                    name,
                    requestedTransport,
                    null,
                    AcpMcpAttachmentState.SkippedInvalidConfig,
                    $"Unsupported MCP transport '{transport}'."));
            }
        }
        return (arr, report);
    }

    public static AcpSessionListResult ParseSessionListResult(JsonElement root)
    {
        var result = new AcpSessionListResult
        {
            NextCursor = TryStr(root, "nextCursor"),
        };
        if (TryArr(root, "sessions") is { } arr)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = TryStr(item, "sessionId") ?? TryStr(item, "id");
                if (string.IsNullOrEmpty(id)) continue;

                var meta = TryClone(item, "_meta");
                var (allScopes, nameSafeScopes) = CollectSessionMetadataScopes(item, meta);

                var cwd = FirstNonEmptyString(allScopes, "cwd", "workingDirectory", "working_directory", "directory");
                var title = FirstNonEmptyString(allScopes, "title", "sessionTitle", "session_title")
                    ?? FirstNonEmptyString(nameSafeScopes, "name");
                var (summary, summaryRole) = ExtractSessionSummary(allScopes);
                var model = ExtractSessionModel(allScopes);
                var messageCount = FirstNonNegativeInt(allScopes, "messageCount", "message_count", "messagesCount", "messages_count", "turnCount", "turn_count", "stepCount");
                var gitBranch = FirstNonEmptyString(allScopes, "gitBranch", "git_branch", "branch");
                var createdAt = FirstTimestamp(allScopes, "createdAt", "created_at", "startedAt", "started_at");
                var updatedAt = FirstTimestamp(allScopes, "updatedAt", "updated_at", "lastModifiedAt", "last_modified_at", "modifiedAt", "lastActivityAt", "last_activity_at", "timestamp")
                    ?? createdAt;

                result.Sessions.Add(new AcpSessionInfo
                {
                    SessionId = id,
                    Cwd = cwd,
                    Title = title,
                    Summary = summary,
                    SummaryRole = summaryRole,
                    Model = model,
                    MessageCount = messageCount,
                    GitBranch = gitBranch,
                    CreatedAt = createdAt,
                    UpdatedAt = updatedAt,
                    Meta = meta,
                });
            }
        }
        return result;
    }

    private static readonly HashSet<string> ExcludedSessionMetaSubObjects = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "git", "auth", "client", "agent", "usage", "workspace", "cost", "tokens",
        "account", "provider", "user", "env", "environment", "error", "permissions", "capabilities",
    };

    private static readonly HashSet<string> NamedSessionMetaNamespaces = new(StringComparer.OrdinalIgnoreCase)
    {
        "session", "omp", "pi", "claude", "codex", "orca", "opencode", "devin", "agy",
        "cursor", "copilot", "goose", "gemini", "amp", "info", "metadata",
    };

    private static (List<JsonElement> AllScopes, List<JsonElement> NameSafeScopes) CollectSessionMetadataScopes(JsonElement item, JsonElement? meta)
    {
        List<JsonElement> allScopes = [with(capacity: 4), item];
        List<JsonElement> nameSafeScopes = [with(capacity: 4), item];
        if (meta is { ValueKind: JsonValueKind.Object } metaObj)
        {
            allScopes.Add(metaObj);
            nameSafeScopes.Add(metaObj);
            foreach (var prop in metaObj.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                if (ExcludedSessionMetaSubObjects.Contains(prop.Name)) continue;
                allScopes.Add(prop.Value);
                if (NamedSessionMetaNamespaces.Contains(prop.Name))
                {
                    nameSafeScopes.Add(prop.Value);
                }
            }
        }
        return (allScopes, nameSafeScopes);
    }

    private static string? FirstNonEmptyString(List<JsonElement> scopes, params string[] keys)
    {
        foreach (var scope in scopes)
        {
            foreach (var key in keys)
            {
                var value = TryStr(scope, key);
                if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            }
        }
        return null;
    }

    private static int? FirstNonNegativeInt(List<JsonElement> scopes, params string[] keys)
    {
        foreach (var scope in scopes)
        {
            foreach (var key in keys)
            {
                if (!scope.TryGetProperty(key, out var prop)) continue;
                if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var num) && num >= 0)
                {
                    return num;
                }
                if (prop.ValueKind == JsonValueKind.String
                    && int.TryParse(prop.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    && parsed >= 0)
                {
                    return parsed;
                }
            }
        }
        return null;
    }

    private static DateTimeOffset? FirstTimestamp(List<JsonElement> scopes, params string[] keys)
    {
        foreach (var scope in scopes)
        {
            foreach (var key in keys)
            {
                if (!scope.TryGetProperty(key, out var prop)) continue;
                if (TryParseTimestamp(prop) is { } dto) return dto;
            }
        }
        return null;
    }

    private static DateTimeOffset? TryParseTimestamp(JsonElement prop)
    {
        if (prop.ValueKind == JsonValueKind.String)
        {
            var ts = prop.GetString();
            if (!string.IsNullOrWhiteSpace(ts))
            {
                if (DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
                {
                    return dto;
                }
                if (long.TryParse(ts, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedNum))
                {
                    return TryUnixTimestamp(parsedNum);
                }
                if (double.TryParse(ts, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDouble))
                {
                    return TryUnixTimestamp(parsedDouble);
                }
            }
            return null;
        }
        if (prop.ValueKind == JsonValueKind.Number)
        {
            if (prop.TryGetInt64(out var num))
            {
                return TryUnixTimestamp(num);
            }
            if (prop.TryGetDouble(out var d))
            {
                return TryUnixTimestamp(d);
            }
        }
        return null;
    }

    private static DateTimeOffset? TryUnixTimestamp(long raw)
    {
        if (raw <= 0) return null;
        try
        {
            // Threshold ~year 33658 in seconds vs year 1970+ in milliseconds.
            return raw >= 100_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(raw)
                : DateTimeOffset.FromUnixTimeSeconds(raw);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static DateTimeOffset? TryUnixTimestamp(double raw)
    {
        if (!double.IsFinite(raw) || raw <= 0) return null;
        try
        {
            var ms = raw >= 100_000_000_000.0
                ? (long)Math.Round(raw)
                : (long)Math.Round(raw * 1000.0);
            return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private static (string? Summary, string? Role) ExtractSessionSummary(List<JsonElement> scopes)
    {
        var assistantPreview = FirstNonEmptyString(scopes, "lastAssistantMessage", "last_assistant_message", "lastReply", "last_reply");
        if (assistantPreview is not null)
        {
            return (assistantPreview, "assistant");
        }
        var explicitRole = FirstNonEmptyString(scopes, "summaryRole", "summary_role", "lastMessageRole", "last_message_role");
        var generic = FirstNonEmptyString(scopes, "summary", "preview", "lastMessage", "last_message", "description");
        if (generic is not null)
        {
            return (generic, explicitRole);
        }
        return (null, null);
    }

    private static string? ExtractSessionModel(List<JsonElement> scopes)
    {
        var fallbackProvider = FirstNonEmptyString(scopes, "provider", "providerId", "provider_id");
        foreach (var scope in scopes)
        {
            var scopeProvider = TryStr(scope, "provider") ?? TryStr(scope, "providerId") ?? TryStr(scope, "provider_id") ?? fallbackProvider;
            foreach (var key in (string[])["model", "modelId", "model_id", "modelName", "model_name"])
            {
                if (!scope.TryGetProperty(key, out var prop)) continue;
                if (prop.ValueKind == JsonValueKind.String && prop.GetString() is { Length: > 0 } str && !string.IsNullOrWhiteSpace(str))
                {
                    var trimmed = str.Trim();
                    return FormatProviderModel(scopeProvider, trimmed);
                }
                if (prop.ValueKind == JsonValueKind.Object)
                {
                    var nestedProvider = TryStr(prop, "provider") ?? TryStr(prop, "providerId") ?? TryStr(prop, "provider_id") ?? scopeProvider;
                    var nestedModel = TryStr(prop, "id") ?? TryStr(prop, "modelId") ?? TryStr(prop, "model_id") ?? TryStr(prop, "name");
                    if (!string.IsNullOrWhiteSpace(nestedModel))
                    {
                        return FormatProviderModel(nestedProvider, nestedModel.Trim());
                    }
                }
            }
        }
        return null;
    }

    private static string FormatProviderModel(string? provider, string model)
    {
        if (string.IsNullOrWhiteSpace(provider) || model.Contains('/'))
        {
            return model;
        }
        return $"{provider.Trim()}/{model}";
    }

    private const int MaxPromptSuggestionChars = 1000;

    [GeneratedRegex(@"\s+")]
    private static partial Regex PromptSuggestionWhitespaceRegex();

    public static string? NormalizePromptSuggestionText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return ValidatePromptSuggestionText(PromptSuggestionWhitespaceRegex().Replace(raw.Trim(), " "));
    }

    public static string? ValidatePromptSuggestionText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxPromptSuggestionChars)
        {
            return null;
        }
        var prompt = text.AsSpan().Trim();
        if (prompt.Equals("NO_PREDICTION", StringComparison.OrdinalIgnoreCase)) return null;
        if (prompt[0] is '{' or '[')
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                return null;
            }
            catch (JsonException)
            {
            }
        }
        return text;
    }

    public static bool TryParsePromptSuggestionsUpdate(JsonElement obj, out IReadOnlyList<string> suggestions)
    {
        suggestions = [];
        if (TryArr(obj, "suggestions") is not { } arr)
        {
            return false;
        }
        suggestions = ParsePromptSuggestionArray(arr, allowAdapterText: false);
        return true;
    }

    public static bool TryExtractPromptSuggestionsFromMeta(JsonElement? meta, out IReadOnlyList<string> suggestions)
    {
        suggestions = [];
        if (meta is not { ValueKind: JsonValueKind.Object } obj
            || !obj.TryGetProperty("promptSuggestions", out var promptSuggestions))
        {
            return false;
        }
        suggestions = TryArr(promptSuggestions, "suggestions") is { } arr
            ? ParsePromptSuggestionArray(arr, allowAdapterText: true)
            : [];
        return true;
    }

    private static List<string> ParsePromptSuggestionArray(JsonElement arr, bool allowAdapterText)
    {
        var list = new List<string>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var suggestion = item.TryGetProperty("prompt", out var prompt)
                ? ParseTextOnlySuggestion(prompt)
                : allowAdapterText ? NormalizePromptSuggestionText(TryStr(item, "text")) : null;
            if (suggestion is not null)
            {
                list.Add(suggestion);
            }
        }
        return list;
    }

    private static string? ParseTextOnlySuggestion(JsonElement prompt)
    {
        if (prompt.ValueKind != JsonValueKind.Array) return null;
        var result = new StringBuilder();
        foreach (var block in prompt.EnumerateArray())
        {
            if (TryStr(block, "type") != "text" || TryStr(block, "text") is not { } text
                || text.Length > MaxPromptSuggestionChars - result.Length)
            {
                return null;
            }
            result.Append(text);
        }
        return ValidatePromptSuggestionText(result.ToString());
    }

    public static AcpSessionInfoUpdate ParseSessionInfoUpdate(JsonElement obj)
    {
        DateTimeOffset? updatedAt = null;
        if (TryStr(obj, "updatedAt") is { Length: > 0 } ts
            && DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            updatedAt = dto;
        }
        return new AcpSessionInfoUpdate
        {
            Title = TryStr(obj, "title"),
            UpdatedAt = updatedAt,
            Meta = TryClone(obj, "_meta"),
        };
    }

    public static AcpSessionNotice? ParseSessionNotice(JsonElement obj)
    {
        var title = TryStr(obj, "title")?.Trim() ?? "";
        var description = TryStr(obj, "description")?.Trim() ?? TryStr(obj, "message")?.Trim();
        if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(description))
        {
            return null;
        }
        var severity = TryStr(obj, "severity")?.Trim().ToLowerInvariant() switch
        {
            "info" => "info",
            "error" or "danger" or "fatal" => "error",
            _ => "warning",
        };
        return new AcpSessionNotice
        {
            Severity = severity,
            Title = AcpSignInUrlRedactor.Redact(string.IsNullOrEmpty(title) ? description! : title),
            Description = !string.IsNullOrEmpty(title) && !string.IsNullOrEmpty(description)
                ? AcpSignInUrlRedactor.Redact(description)
                : null,
            Code = TryStr(obj, "code"),
            Meta = TryClone(obj, "_meta"),
        };
    }

    public static AcpCompactionUpdate ParseCompactionUpdate(string sessionUpdateKind, JsonElement obj)
    {
        var status = TryStr(obj, "status") ?? (sessionUpdateKind == "compaction_summary_chunk" ? "in_progress" : "started");
        var summary = TryStr(obj, "summary");
        if (string.IsNullOrEmpty(summary) && TryObj(obj, "content") is { } block)
        {
            summary = ExtractContentBlockText(block);
        }
        return new AcpCompactionUpdate
        {
            CompactionId = TryStr(obj, "compactionId") ?? TryStr(obj, "id") ?? "compaction",
            Status = status,
            Summary = summary,
            PreTokens = TryLong(obj, "preTokens") ?? TryLong(obj, "tokensBefore"),
            PostTokens = TryLong(obj, "postTokens") ?? TryLong(obj, "tokensAfter"),
            Meta = TryClone(obj, "_meta"),
        };
    }

    public static AcpCursorUpdate? ParseCursorUpdate(JsonElement obj)
    {
        var cursorId = TryStr(obj, "cursorId") ?? TryStr(obj, "cursor");
        if (string.IsNullOrWhiteSpace(cursorId)) return null;
        return new AcpCursorUpdate
        {
            CursorId = cursorId,
            MessageId = TryStr(obj, "messageId"),
            Meta = TryClone(obj, "_meta"),
        };
    }

    public static AcpContentAnnotations? ParseAnnotations(JsonElement block)
    {
        if (TryObj(block, "annotations") is not { } ann) return null;
        var res = new AcpContentAnnotations
        {
            Priority = TryDouble(ann, "priority"),
        };
        if (TryArr(ann, "audience") is { } aud)
        {
            foreach (var item in aud.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } role)
                {
                    res.Audience.Add(role);
                }
            }
        }
        if (TryStr(ann, "lastModified") is { Length: > 0 } lm
            && DateTimeOffset.TryParse(lm, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            res.LastModified = dto;
        }
        return res.Audience.Count == 0 && res.Priority is null && res.LastModified is null ? null : res;
    }

    public static AcpAudioContent? ExtractAudioContent(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object) return null;
        if (!string.Equals(TryStr(block, "type"), "audio", StringComparison.OrdinalIgnoreCase)) return null;
        var data = TryStr(block, "data");
        if (string.IsNullOrWhiteSpace(data)) return null;
        return new AcpAudioContent
        {
            Base64Data = data,
            MimeType = TryStr(block, "mimeType") ?? "audio/wav",
            Annotations = ParseAnnotations(block),
        };
    }

    public static AcpEmbeddedResourceContent? ExtractEmbeddedResource(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object) return null;
        if (!string.Equals(TryStr(block, "type"), "resource", StringComparison.OrdinalIgnoreCase)) return null;
        if (TryObj(block, "resource") is not { } res) return null;
        var uri = TryStr(res, "uri");
        if (string.IsNullOrWhiteSpace(uri)) return null;
        return new AcpEmbeddedResourceContent
        {
            Uri = uri,
            MimeType = TryStr(res, "mimeType"),
            Text = TryStr(res, "text"),
            Blob = TryStr(res, "blob"),
            Annotations = ParseAnnotations(block),
        };
    }

    public static List<AcpPlanEntry> ParsePlanEntries(JsonElement arr)
    {
        if (arr.ValueKind != JsonValueKind.Array) return [];
        List<AcpPlanEntry> list = [with(capacity: arr.GetArrayLength())];
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var content = TryStr(item, "content")
                ?? TryStr(item, "subject")
                ?? TryStr(item, "title")
                ?? TryStr(item, "text")
                ?? TryStr(item, "step")
                ?? TryStr(item, "name")
                ?? TryStr(item, "description");
            if (string.IsNullOrWhiteSpace(content)) continue;
            var normalizedStatus = NormalizeTaskStatus(TryStr(item, "status") ?? TryStr(item, "state"));
            if (normalizedStatus is null)
            {
                var doneBool = TryBool(item, "completed") ?? TryBool(item, "done");
                normalizedStatus = doneBool == true ? "completed" : "pending";
            }
            var entry = new AcpPlanEntry
            {
                Id = TryId(item, "id") ?? TryId(item, "taskId") ?? TryId(item, "task_id"),
                Content = content,
                ActiveForm = TryStr(item, "activeForm"),
                Priority = TryStr(item, "priority") ?? "medium",
                Status = normalizedStatus,
                Owner = TryStr(item, "owner"),
            };
            if ((TryArr(item, "blockedBy") ?? TryArr(item, "dependencies")) is { } deps)
            {
                foreach (var d in deps.EnumerateArray())
                {
                    var depId = NormalizeTaskId(d.ValueKind == JsonValueKind.String ? d.GetString() : d.GetRawText());
                    if (!string.IsNullOrWhiteSpace(depId)) entry.BlockedBy.Add(depId);
                }
            }
            list.Add(entry);
        }
        return list;
    }

    /// <summary>
    /// Parses Markdown checklists (e.g. Copilot <c>update_todo</c>, Cline <c>update_todo_list</c>/<c>focus_chain</c>,
    /// Goose <c>todo__write</c>) into structured <see cref="AcpPlanEntry"/> items.
    /// </summary>
    public static List<AcpPlanEntry> ParseMarkdownChecklistEntries(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return [];
        List<AcpPlanEntry> entries = [];
        foreach (var rawLine in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var match = MarkdownCheckboxLineRegex().Match(rawLine);
            if (!match.Success) continue;
            var marker = match.Groups[1].Value;
            var text = match.Groups[2].Value.Trim();
            if (string.IsNullOrEmpty(text)) continue;
            var status = marker switch
            {
                "x" or "X" => "completed",
                "-" or "~" or ">" or "/" => "in_progress",
                _ => "pending",
            };
            entries.Add(new AcpPlanEntry
            {
                Content = text,
                Status = status,
            });
        }
        return entries;
    }

    private static void ApplySubagentInputMetadata(AcpToolCallUpdate tc, string defaultType)
    {
        if (tc.RawInput is { ValueKind: JsonValueKind.Object } ri)
        {
            var mode = TryStr(ri, "mode");
            if (string.Equals(mode, "background", StringComparison.OrdinalIgnoreCase)
                || TryBool(ri, "async") == true
                || TryBool(ri, "is_async") == true)
            {
                tc.IsBackground = true;
                tc.SubagentRunsAsynchronously = true;
            }

            tc.SubagentType ??= TryStr(ri, "agent_name")
                ?? TryStr(ri, "agentName")
                ?? TryStr(ri, "subagent_name")
                ?? TryStr(ri, "subagentName")
                ?? TryStr(ri, "agent")
                ?? TryStr(ri, "role")
                ?? TryStr(ri, "mode_slug")
                ?? (mode is not null
                    && !string.Equals(mode, "background", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(mode, "sync", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(mode, "foreground", StringComparison.OrdinalIgnoreCase)
                    ? mode
                    : null)
                ?? TryStr(ri, "recipe")
                ?? TryStr(ri, "source")
                ?? TryStr(ri, "name");

            tc.SubagentPrompt ??= TryStr(ri, "prompt")
                ?? TryStr(ri, "Prompt")
                ?? TryStr(ri, "objective")
                ?? TryStr(ri, "goal")
                ?? TryStr(ri, "instructions")
                ?? TryStr(ri, "query")
                ?? TryStr(ri, "task")
                ?? TryStr(ri, "message")
                ?? TryStr(ri, "context")
                ?? TryStr(ri, "input");

            // Hermes batch delegation (`delegate_task({ tasks: [{ goal, role, context }] })`) or multi-task spawns.
            if (string.IsNullOrWhiteSpace(tc.SubagentPrompt) && TryArr(ri, "tasks") is { } batchTasks && batchTasks.GetArrayLength() > 0)
            {
                List<string> goals = [];
                string? firstRole = null;
                foreach (var taskEl in batchTasks.EnumerateArray())
                {
                    if (taskEl.ValueKind != JsonValueKind.Object) continue;
                    firstRole ??= TryStr(taskEl, "role") ?? TryStr(taskEl, "agent") ?? TryStr(taskEl, "agent_name");
                    var g = TryStr(taskEl, "goal") ?? TryStr(taskEl, "prompt") ?? TryStr(taskEl, "task") ?? TryStr(taskEl, "description");
                    if (!string.IsNullOrWhiteSpace(g)) goals.Add(g.Trim());
                }
                if (firstRole is not null)
                {
                    tc.SubagentType ??= firstRole;
                }
                else if (goals.Count > 1)
                {
                    tc.SubagentType ??= $"batch ({goals.Count})";
                }
                if (goals.Count > 0)
                {
                    tc.SubagentPrompt = string.Join("\n", goals.Select((g, i) => $"{i + 1}. {g}"));
                    tc.Description ??= goals.Count == 1
                        ? FirstLineTruncated(goals[0], 100)
                        : $"{goals.Count} tasks: {FirstLineTruncated(goals[0], 80)}";
                }
            }

            if (string.IsNullOrWhiteSpace(tc.Description) && tc.SubagentPrompt is { Length: > 0 } prompt)
            {
                tc.Description = FirstLineTruncated(prompt, 100);
            }
        }
        tc.SubagentType ??= defaultType;
    }

    internal static bool TryExtractTodoWorkflowEntries(
        JsonElement ri,
        out List<AcpPlanEntry> entries,
        out bool isExplicitClear,
        out bool isReadOnly)
    {
        entries = [];
        isExplicitClear = false;
        isReadOnly = false;

        var cmd = TryStr(ri, "command") ?? TryStr(ri, "action") ?? TryStr(ri, "op");
        if (cmd is not null)
        {
            if (cmd.Equals("view", StringComparison.OrdinalIgnoreCase)
                || cmd.Equals("read", StringComparison.OrdinalIgnoreCase)
                || cmd.Equals("load", StringComparison.OrdinalIgnoreCase)
                || cmd.Equals("get", StringComparison.OrdinalIgnoreCase)
                || cmd.Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                isReadOnly = true;
                return true;
            }
            if (cmd.Equals("clear", StringComparison.OrdinalIgnoreCase)
                || cmd.Equals("reset", StringComparison.OrdinalIgnoreCase))
            {
                isExplicitClear = true;
                return true;
            }
        }

        foreach (var arrKey in (ReadOnlySpan<string>)["todos", "tasks", "task_list", "items", "steps", "plan", "entries"])
        {
            if (TryArr(ri, arrKey) is { } arr)
            {
                if (arr.GetArrayLength() == 0)
                {
                    isExplicitClear = true;
                }
                else
                {
                    entries = ParsePlanEntries(arr);
                }
                return true;
            }
        }

        // Oh-My-Pi phased todo format: `{ phases: [{ name, tasks: [{ content, status }] }] }`.
        if (TryArr(ri, "phases") is { } phases)
        {
            if (phases.GetArrayLength() == 0)
            {
                isExplicitClear = true;
                return true;
            }
            foreach (var phase in phases.EnumerateArray())
            {
                if (phase.ValueKind != JsonValueKind.Object) continue;
                var phaseTasks = TryArr(phase, "tasks") ?? TryArr(phase, "todos") ?? TryArr(phase, "items");
                if (phaseTasks is { } pt)
                {
                    entries.AddRange(ParsePlanEntries(pt));
                }
            }
            return entries.Count > 0;
        }

        // Markdown checklist string (Copilot `update_todo`, Cline `update_todo_list`/`focus_chain`, Goose `todo__write`).
        foreach (var strKey in (ReadOnlySpan<string>)["todos", "todo", "todo_list", "task_progress", "checklist", "markdown", "content"])
        {
            if (ri.TryGetProperty(strKey, out var strEl) && strEl.ValueKind == JsonValueKind.String)
            {
                var raw = strEl.GetString();
                if (string.IsNullOrWhiteSpace(raw))
                {
                    isExplicitClear = true;
                    return true;
                }
                entries = ParseMarkdownChecklistEntries(raw);
                return entries.Count > 0;
            }
        }

        return false;
    }

    [GeneratedRegex(@"^\s*(?:[-*+]|\d+[.)])\s+\[([ xX\-~>/])\]\s+(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownCheckboxLineRegex();

    public static List<AcpAvailableCommand> ParseAvailableCommands(JsonElement arr, IAcpDialect dialect)
    {
        if (arr.ValueKind != JsonValueKind.Array) return [];
        List<AcpAvailableCommand> list = [with(capacity: arr.GetArrayLength())];
        var withheld = dialect.WithheldCommands;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = TryStr(item, "name");
            if (string.IsNullOrEmpty(name)) continue;
            var rawName = name.Trim();
            var stripDollar = dialect.SkillProfile?.SkillPrefix == '$';
            var bare = stripDollar ? rawName.TrimStart('/', '$') : rawName.TrimStart('/');
            if (withheld.Contains(bare, StringComparer.OrdinalIgnoreCase)) continue;

            var cmd = new AcpAvailableCommand
            {
                Name = bare,
                Description = TryStr(item, "description") ?? "",
                InputHint = TryStr(TryObj(item, "input"), "hint"),
                Meta = TryClone(item, "_meta"),
            };
            if (stripDollar && rawName.StartsWith('$', StringComparison.Ordinal))
            {
                cmd.IsSkill = true;
            }
            if (dialect.ExtractSkillDescription(cmd) is { } skillDesc)
            {
                cmd.IsSkill = true;
                cmd.Description = skillDesc;
            }
            list.Add(cmd);
        }
        return list;
    }

    public static AcpContextUsage ParseUsageUpdate(JsonElement obj)
    {
        var usage = new AcpContextUsage
        {
            Used = TryLong(obj, "used") ?? 0,
            Size = TryLong(obj, "size") ?? 0,
        };
        if (TryObj(obj, "cost") is { } cost)
        {
            if (cost.TryGetProperty("amount", out var amt) && amt.TryGetDouble(out var d)) usage.CostAmount = d;
            usage.CostCurrency = TryStr(cost, "currency");
        }
        return usage;
    }

    public static string? ExtractContentBlockText(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object) return null;
        return TryStr(block, "type") switch
        {
            "text" => TryStr(block, "text"),
            "resource_link" => TryStr(block, "name") ?? TryStr(block, "uri"),
            "resource" => TryStr(TryObj(block, "resource"), "text"),
            _ => null,
        };
    }

    /// <summary>Extracts an ACP <c>type: "image"</c> content block (or image resource / image resource_link).</summary>
    public static AcpImageContent? ExtractImageContent(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object) return null;
        var bType = TryStr(block, "type");
        if (string.Equals(bType, "image", StringComparison.OrdinalIgnoreCase))
        {
            var rawData = TryStr(block, "data") ?? TryStr(block, "b64_json") ?? TryStr(block, "b64Json");
            var mime = TryStr(block, "mimeType") ?? TryStr(block, "mime_type");
            var uri = TryStr(block, "uri") ?? TryStr(block, "url");
            var path = TryStr(block, "path") ?? TryStr(block, "filePath") ?? TryStr(block, "file_path");
            var alt = TryStr(block, "altText") ?? TryStr(block, "alt") ?? TryStr(block, "description") ?? TryStr(block, "name");
            var created = CreateImageContent(rawData, mime, uri, path, alt, TryInt(block, "width"), TryInt(block, "height"));
            created?.Annotations = ParseAnnotations(block);
            return created;
        }
        if (string.Equals(bType, "resource", StringComparison.OrdinalIgnoreCase) && TryObj(block, "resource") is { } res)
        {
            var mime = TryStr(res, "mimeType") ?? TryStr(res, "mime_type");
            var uri = TryStr(res, "uri");
            var blob = TryStr(res, "blob") ?? TryStr(res, "data");
            if ((mime is not null && mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(uri) && HasImageExtension(uri)))
            {
                return CreateImageContent(blob, mime, uri, null, TryStr(res, "name") ?? TryStr(block, "name"), null, null);
            }
        }
        if (string.Equals(bType, "resource_link", StringComparison.OrdinalIgnoreCase))
        {
            var mime = TryStr(block, "mimeType") ?? TryStr(block, "mime_type");
            var uri = TryStr(block, "uri");
            if ((mime is not null && mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(uri) && HasImageExtension(uri)))
            {
                return CreateImageContent(null, mime, uri, null, TryStr(block, "name") ?? TryStr(block, "title"), null, null);
            }
        }
        return null;
    }

    /// <summary>Translates Codex/agent custom <c>image_generation_*</c> session updates into a unified <see cref="AcpToolCallUpdate"/>.</summary>
    public static AcpToolCallUpdate ParseImageGenerationNotification(string sessionUpdateKind, JsonElement upd, IAcpDialect dialect)
    {
        var callId = TryStr(upd, "toolCallId")
            ?? TryStr(upd, "callId")
            ?? TryStr(upd, "call_id")
            ?? TryStr(upd, "id")
            ?? "image-gen-1";

        var status = TryStr(upd, "status") ?? sessionUpdateKind switch
        {
            "image_generation_begin" => "in_progress",
            "image_generation_partial" or "image_generation_update" => "in_progress",
            "image_generation_end" => "completed",
            _ => "in_progress",
        };
        if (TryStr(upd, "error") is { Length: > 0 } errText)
        {
            status = "failed";
        }
        else
        {
            errText = null;
        }

        var tc = new AcpToolCallUpdate
        {
            ToolCallId = callId,
            Name = TryStr(upd, "name") ?? "image_generation",
            Title = TryStr(upd, "title") ?? TryStr(upd, "revised_prompt") ?? TryStr(upd, "revisedPrompt") ?? TryStr(upd, "prompt") ?? "Image generation",
            Kind = "image",
            Status = status,
            IsImageGeneration = true,
            ImagePrompt = TryStr(upd, "revised_prompt") ?? TryStr(upd, "revisedPrompt") ?? TryStr(upd, "prompt"),
            ImageProgress = ExtractProgress(upd),
            ImageAspectRatio = ExtractAspectRatio(upd),
            RawOutput = upd,
            Meta = TryProp(upd, "_meta"),
        };

        if (!string.IsNullOrEmpty(errText))
        {
            tc.Stderr = errText;
        }

        ExtractImagesFromPayload(upd, tc.Images, tc.ImagePrompt);
        ClassifyToolSemantics(tc);
        dialect.NormalizeToolUpdate(tc);
        ExtractExplicitImageFields(tc, inheritedKind: null, inheritedName: null);
        FinalizeDetachedToolPayloads(tc);
        return tc;
    }

    internal static bool IsImageGenerationTool(string? toolName, string? kind, string? title)
    {
        if (string.Equals(kind, "image", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "image_generation", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (MatchesImageGenName(toolName)) return true;
        if (!string.IsNullOrWhiteSpace(title))
        {
            var trimmed = title.Trim();
            if (trimmed.StartsWith("Run ", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[4..].TrimStart();
            var sep = trimmed.IndexOfAny([':', '(', ' ']);
            var head = sep > 0 ? trimmed[..sep] : trimmed;
            if (MatchesImageGenName(head)) return true;
            if (trimmed.Contains("image_generation", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("generate_image", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("Image generation", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Generating image", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Generate image", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesImageGenName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = name.Trim();
        if (n.Equals("image_generation", StringComparison.OrdinalIgnoreCase)
            || n.Equals("image_gen", StringComparison.OrdinalIgnoreCase)
            || n.Equals("generate_image", StringComparison.OrdinalIgnoreCase)
            || n.Equals("create_image", StringComparison.OrdinalIgnoreCase)
            || n.Equals("text_to_image", StringComparison.OrdinalIgnoreCase)
            || n.Equals("cursor/generate_image", StringComparison.OrdinalIgnoreCase)
            || n.Equals("ImageGeneration", StringComparison.OrdinalIgnoreCase)
            || n.Equals("GenerateImage", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        // MCP or namespaced image generation tools (e.g. mcp__openai__generate_image, codex.image_generation).
        return n.Contains("generate_image", StringComparison.OrdinalIgnoreCase)
            || n.Contains("image_generation", StringComparison.OrdinalIgnoreCase)
            || n.Contains("image_gen", StringComparison.OrdinalIgnoreCase)
            || n.Contains("text_to_image", StringComparison.OrdinalIgnoreCase);
    }

    private const int MaxExplicitImageScanNodes = 512;
    private const int MaxExplicitImageScanDepth = 8;
    private const int MaxExplicitImageTextChars = 128 * 1024;
    private const int MaxExtractedToolImages = 12;

    private static readonly Regex ExplicitImageUrlInTextPattern = new(
        "\\\"(?:pictureUrl|picture_url|picUrl|pic_url|image|imageUrl|image_url|imageUri|image_uri|qrCode|qr_code|qrCodeUrl|qr_code_url|payOrderQrCodeUrl|pay_order_qr_code_url|paymentQrCodeUrl|payment_qr_code_url)\\\"\\s*:\\s*\\\"(?<value>[^\\\"]+)\\\"",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex MarkdownImageInTextPattern = new(
        "!\\[(?<alt>[^\\]]{0,200})\\]\\((?<value>(?:https?://|data:image/|file://)[^)\\s]+)(?:\\s+[^)]*)?\\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private sealed class ExplicitImageScanState
    {
        public int Nodes;
    }

    internal static void ExtractImageGenerationMetadata(AcpToolCallUpdate tc)
    {
        if (tc.RawInput is { ValueKind: JsonValueKind.Object } rawIn)
        {
            if (tc.IsImageGeneration || tc.Images.Count > 0)
            {
                tc.ImagePrompt ??= TryStr(rawIn, "revised_prompt")
                    ?? TryStr(rawIn, "revisedPrompt")
                    ?? TryStr(rawIn, "prompt")
                    ?? TryStr(rawIn, "description");
                tc.ImageAspectRatio ??= ExtractAspectRatio(rawIn);
            }
        }

        if (tc.RawOutput is { ValueKind: JsonValueKind.Object } rawOut)
        {
            var hasRevisedPrompt = rawOut.TryGetProperty("revised_prompt", out _) || rawOut.TryGetProperty("revisedPrompt", out _);
            var hasImageResult = rawOut.TryGetProperty("result", out _)
                || rawOut.TryGetProperty("fileId", out _)
                || rawOut.TryGetProperty("saved_path", out _)
                || rawOut.TryGetProperty("savedPath", out _);
            var hasExplicitImageFields = rawOut.TryGetProperty("b64_json", out _)
                || rawOut.TryGetProperty("b64Json", out _)
                || rawOut.TryGetProperty("partial_image_b64", out _)
                || rawOut.TryGetProperty("partialImageB64", out _)
                || rawOut.TryGetProperty("image_base64", out _)
                || rawOut.TryGetProperty("imageBase64", out _)
                || (hasRevisedPrompt && hasImageResult);
            if (hasExplicitImageFields)
            {
                tc.IsImageGeneration = true;
                if (string.IsNullOrWhiteSpace(tc.Kind) || string.Equals(tc.Kind, "other", StringComparison.OrdinalIgnoreCase))
                {
                    tc.Kind = "image";
                }
            }

            if (tc.IsImageGeneration || tc.Images.Count > 0)
            {
                tc.ImagePrompt = TryStr(rawOut, "revised_prompt")
                    ?? TryStr(rawOut, "revisedPrompt")
                    ?? TryStr(rawOut, "prompt")
                    ?? tc.ImagePrompt;
                tc.ImageProgress ??= ExtractProgress(rawOut);
                tc.ImageAspectRatio ??= ExtractAspectRatio(rawOut);
                if (tc.IsImageGeneration)
                {
                    ExtractImagesFromPayload(rawOut, tc.Images, tc.ImagePrompt);
                }
            }
        }
        else if (tc.IsImageGeneration && tc.RawOutput is { ValueKind: JsonValueKind.String } rawOutStr
            && rawOutStr.GetString() is { Length: > 0 } strOut)
        {
            if (CreateImageFromAmbiguousValue(strOut, null, tc.ImagePrompt) is { } img)
            {
                AddUniqueImage(tc.Images, img);
            }
        }

        if (tc.Meta is { ValueKind: JsonValueKind.Object } meta)
        {
            if (tc.IsImageGeneration || tc.Images.Count > 0)
            {
                tc.ImageProgress ??= ExtractProgress(meta);
                tc.ImageAspectRatio ??= ExtractAspectRatio(meta);
                tc.ImagePrompt ??= TryStr(meta, "revised_prompt") ?? TryStr(meta, "revisedPrompt") ?? TryStr(meta, "prompt");
                if (tc.IsImageGeneration)
                {
                    ExtractImagesFromPayload(meta, tc.Images, tc.ImagePrompt);
                }
            }
        }

        if (tc.IsImageGeneration && tc.Locations.Count > 0)
        {
            foreach (var loc in tc.Locations)
            {
                if (HasImageExtension(loc.Path))
                {
                    if (CreateImageContent(null, null, null, loc.Path, tc.ImagePrompt, null, null) is { } locImg)
                    {
                        AddUniqueImage(tc.Images, locImg);
                    }
                }
            }
        }

        if (tc.IsImageGeneration && !string.IsNullOrWhiteSpace(tc.ImagePrompt))
        {
            for (var i = 0; i < tc.Images.Count; i++)
            {
                tc.Images[i].AltText ??= tc.ImagePrompt;
            }
        }
    }

    /// <summary>
    /// Local tools (shell, file read/search/edit) echo file contents, so a <c>![x](url)</c> in their output is
    /// source text, not a result to show. Only MCP / fetch / image tools get image cards extracted.
    /// Untyped <c>tool_call_update</c> deltas (no kind and no name) are also skipped so follow-up frames from
    /// local tools never leak README badges or source markdown as image cards.
    /// </summary>
    private static bool ShouldExtractExplicitImages(AcpToolCallUpdate tc, string? inheritedKind, string? inheritedName)
    {
        var kind = !string.IsNullOrWhiteSpace(tc.Kind) ? tc.Kind : inheritedKind;
        if (!string.IsNullOrEmpty(kind)
            && kind.ToLowerInvariant() is "read" or "edit" or "delete" or "move" or "search" or "execute" or "think" or "switch_mode")
        {
            return false;
        }
        if (tc.IsImageGeneration
            || string.Equals(kind, "image", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "fetch", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var n = !string.IsNullOrWhiteSpace(tc.Name) ? tc.Name : inheritedName;
        if (string.IsNullOrEmpty(n))
        {
            return false;
        }
        if (n.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("mcp:", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("mcp/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return n.ToLowerInvariant() is not ("bash" or "read" or "grep" or "glob" or "edit" or "write" or "multiedit"
            or "notebookedit" or "ls" or "shell" or "exec_command" or "terminal"
            or "read_file" or "write_file" or "edit_file" or "delete_file" or "move_file"
            or "view_file" or "str_replace" or "str_replace_editor" or "apply_patch"
            or "grep_files" or "grep_search" or "search_files" or "find_files" or "find_by_name"
            or "list_files" or "list_dir" or "run_command" or "execute_command" or "rg" or "fd");
    }

    private static bool IsUnsupportedScrapedImageUri(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith("data:image/svg+xml", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var clean = trimmed.Split('?', '#')[0];
        if (clean.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Host.Equals("img.shields.io", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("badgen.net", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("flat.badgen.net", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        return false;
    }

    private static void ExtractExplicitImageFields(AcpToolCallUpdate tc, string? inheritedKind, string? inheritedName)
    {
        if (!ShouldExtractExplicitImages(tc, inheritedKind, inheritedName)) return;
        var state = new ExplicitImageScanState();
        if (tc.RawOutput is { } rawOut)
        {
            ScanExplicitImageFields(rawOut, tc.Images, state, depth: 0);
        }
        if (tc.Meta is { } meta)
        {
            ScanExplicitImageFields(meta, tc.Images, state, depth: 0);
        }
        foreach (var text in tc.TextOutputs)
        {
            if (tc.Images.Count >= MaxExtractedToolImages) break;
            ScanExplicitImageText(text, tc.Images, state);
        }
    }

    private static void ScanExplicitImageText(string? text, List<AcpImageContent> target, ExplicitImageScanState state)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxExplicitImageTextChars || !ContainsExplicitImageFieldName(text)) return;
        var trimmed = text.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                ScanExplicitImageFields(doc.RootElement, target, state, depth: 0);
            }
            catch (JsonException)
            {
            }
        }

        var regexText = text.Contains("\\\"", StringComparison.Ordinal)
            ? text.Replace("\\\"", "\"", StringComparison.Ordinal)
            : text;
        foreach (Match match in ExplicitImageUrlInTextPattern.Matches(regexText))
        {
            if (target.Count >= MaxExtractedToolImages) break;
            var value = match.Groups["value"].Value;
            if (CreateImageFromAmbiguousValue(value, null, alt: null) is { } image)
            {
                AddUniqueImage(target, image);
            }
        }

        foreach (Match match in MarkdownImageInTextPattern.Matches(regexText))
        {
            if (target.Count >= MaxExtractedToolImages) break;
            var value = match.Groups["value"].Value;
            if (IsUnsupportedScrapedImageUri(value)) continue;
            var alt = match.Groups["alt"].Value;
            if (CreateImageFromAmbiguousValue(value, null, alt) is { } image)
            {
                AddUniqueImage(target, image);
            }
        }
    }

    private static void ScanExplicitImageFields(JsonElement element, List<AcpImageContent> target, ExplicitImageScanState state, int depth)
    {
        if (target.Count >= MaxExtractedToolImages
            || depth > MaxExplicitImageScanDepth
            || state.Nodes++ >= MaxExplicitImageScanNodes)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var alt = TryStr(element, "productName")
                    ?? TryStr(element, "product_name")
                    ?? TryStr(element, "name")
                    ?? TryStr(element, "title")
                    ?? TryStr(element, "alt");
                foreach (var prop in element.EnumerateObject())
                {
                    if (target.Count >= MaxExtractedToolImages || state.Nodes >= MaxExplicitImageScanNodes) return;
                    if (prop.Value.ValueKind == JsonValueKind.String
                        && IsExplicitImageFieldName(prop.Name)
                        && prop.Value.GetString() is { Length: > 0 } explicitValue)
                    {
                        if (CreateImageFromAmbiguousValue(explicitValue, null, alt) is { } explicitImage)
                        {
                            AddUniqueImage(target, explicitImage);
                        }
                    }
                    ScanExplicitImageFields(prop.Value, target, state, depth + 1);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (target.Count >= MaxExtractedToolImages || state.Nodes >= MaxExplicitImageScanNodes) return;
                    ScanExplicitImageFields(item, target, state, depth + 1);
                }
                break;
            case JsonValueKind.String:
                if (element.GetString() is { Length: > 24 and <= MaxExplicitImageTextChars } nested
                    && ContainsExplicitImageFieldName(nested))
                {
                    var trimmed = nested.Trim();
                    if (!trimmed.StartsWith('{') && !trimmed.StartsWith('[')) return;
                    try
                    {
                        using var doc = JsonDocument.Parse(trimmed);
                        ScanExplicitImageFields(doc.RootElement, target, state, depth + 1);
                    }
                    catch (JsonException)
                    {
                    }
                }
                break;
        }
    }

    private static bool IsExplicitImageFieldName(string name) =>
        string.Equals(name, "pictureUrl", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "picture_url", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "picUrl", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "pic_url", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "image", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "imageUrl", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "image_url", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "imageUri", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "image_uri", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "qrCode", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "qr_code", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "qrCodeUrl", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "qr_code_url", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "payOrderQrCodeUrl", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "pay_order_qr_code_url", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "paymentQrCodeUrl", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "payment_qr_code_url", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsExplicitImageFieldName(string text) =>
        text.Contains("pictureUrl", StringComparison.OrdinalIgnoreCase)
        || text.Contains("picture_url", StringComparison.OrdinalIgnoreCase)
        || text.Contains("picUrl", StringComparison.OrdinalIgnoreCase)
        || text.Contains("pic_url", StringComparison.OrdinalIgnoreCase)
        || text.Contains("image", StringComparison.OrdinalIgnoreCase)
        || text.Contains("imageUrl", StringComparison.OrdinalIgnoreCase)
        || text.Contains("image_url", StringComparison.OrdinalIgnoreCase)
        || text.Contains("imageUri", StringComparison.OrdinalIgnoreCase)
        || text.Contains("image_uri", StringComparison.OrdinalIgnoreCase)
        || text.Contains("qrCode", StringComparison.OrdinalIgnoreCase)
        || text.Contains("qr_code", StringComparison.OrdinalIgnoreCase)
        || text.Contains("paymentQrCodeUrl", StringComparison.OrdinalIgnoreCase)
        || text.Contains("payment_qr_code_url", StringComparison.OrdinalIgnoreCase)
        || text.Contains("![", StringComparison.Ordinal);

    internal static void ExtractImagesFromPayload(JsonElement obj, List<AcpImageContent> target, string? defaultAlt)
    {
        if (obj.ValueKind != JsonValueKind.Object) return;

        var mime = TryStr(obj, "mimeType") ?? TryStr(obj, "mime_type") ?? TryStr(obj, "output_format");
        if (!string.IsNullOrEmpty(mime) && !mime.Contains('/'))
        {
            mime = $"image/{mime.ToLowerInvariant()}";
        }
        var width = TryInt(obj, "width");
        var height = TryInt(obj, "height");
        var alt = TryStr(obj, "revised_prompt") ?? TryStr(obj, "revisedPrompt") ?? TryStr(obj, "altText") ?? TryStr(obj, "alt") ?? defaultAlt;
        var path = TryStr(obj, "saved_path")
            ?? TryStr(obj, "savedPath")
            ?? TryStr(obj, "image_path")
            ?? TryStr(obj, "imagePath")
            ?? TryStr(obj, "output_path")
            ?? TryStr(obj, "outputPath")
            ?? TryStr(obj, "file_path")
            ?? TryStr(obj, "filePath")
            ?? TryStr(obj, "filename")
            ?? TryStr(obj, "path");
        var uri = TryStr(obj, "uri")
            ?? TryStr(obj, "image_url")
            ?? TryStr(obj, "imageUrl")
            ?? TryStr(obj, "pictureUrl")
            ?? TryStr(obj, "picture_url")
            ?? TryStr(obj, "url");

        var b64 = TryStr(obj, "b64_json")
            ?? TryStr(obj, "b64Json")
            ?? TryStr(obj, "image_base64")
            ?? TryStr(obj, "imageBase64")
            ?? TryStr(obj, "partial_image_b64")
            ?? TryStr(obj, "partialImageB64")
            ?? TryStr(obj, "base64")
            ?? TryStr(obj, "data");

        if (b64 is not null || path is not null || uri is not null)
        {
            if (CreateImageContent(b64, mime, uri, path, alt, width, height) is { } direct)
            {
                AddUniqueImage(target, direct);
            }
        }

        if (obj.TryGetProperty("result", out var resultEl) && resultEl.ValueKind == JsonValueKind.String
            && resultEl.GetString() is { Length: > 0 } resStr)
        {
            if (CreateImageFromAmbiguousValue(resStr, mime, alt) is { } resImg)
            {
                if (!string.IsNullOrEmpty(path) && string.IsNullOrEmpty(resImg.FilePath)) resImg.FilePath = path;
                AddUniqueImage(target, resImg);
            }
        }

        if (obj.TryGetProperty("image", out var imageEl))
        {
            if (imageEl.ValueKind == JsonValueKind.Object)
            {
                ExtractImagesFromPayload(imageEl, target, alt);
            }
            else if (imageEl.ValueKind == JsonValueKind.String && imageEl.GetString() is { Length: > 0 } imgStr
                && CreateImageFromAmbiguousValue(imgStr, mime, alt) is { } strImg)
            {
                AddUniqueImage(target, strImg);
            }
        }

        if (TryArr(obj, "images") is { } imagesArr)
        {
            foreach (var entry in imagesArr.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object)
                {
                    if (ExtractImageContent(entry) is { } blockImg)
                    {
                        blockImg.AltText ??= alt;
                        AddUniqueImage(target, blockImg);
                    }
                    else
                    {
                        ExtractImagesFromPayload(entry, target, alt);
                    }
                }
                else if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { Length: > 0 } s
                    && CreateImageFromAmbiguousValue(s, mime, alt) is { } sImg)
                {
                    AddUniqueImage(target, sImg);
                }
            }
        }
    }

    internal static void AddUniqueImage(List<AcpImageContent> list, AcpImageContent candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate.Base64Data)
            && string.IsNullOrWhiteSpace(candidate.FilePath)
            && string.IsNullOrWhiteSpace(candidate.Uri))
        {
            return;
        }
        for (var i = 0; i < list.Count; i++)
        {
            var existing = list[i];
            var sameFile = !string.IsNullOrEmpty(existing.FilePath) && !string.IsNullOrEmpty(candidate.FilePath)
                && string.Equals(existing.FilePath, candidate.FilePath, StringComparison.OrdinalIgnoreCase);
            var sameUri = !string.IsNullOrEmpty(existing.Uri) && !string.IsNullOrEmpty(candidate.Uri)
                && string.Equals(existing.Uri, candidate.Uri, StringComparison.OrdinalIgnoreCase);
            var sameData = !string.IsNullOrEmpty(existing.Base64Data) && !string.IsNullOrEmpty(candidate.Base64Data)
                && string.Equals(existing.Base64Data, candidate.Base64Data, StringComparison.Ordinal);
            if (sameFile || sameUri || sameData)
            {
                existing.Base64Data ??= candidate.Base64Data;
                existing.MimeType ??= candidate.MimeType;
                existing.Uri ??= candidate.Uri;
                existing.FilePath ??= candidate.FilePath;
                existing.AltText ??= candidate.AltText;
                existing.Width ??= candidate.Width;
                existing.Height ??= candidate.Height;
                return;
            }
        }
        list.Add(candidate);
    }

    private static AcpImageContent? CreateImageFromAmbiguousValue(string value, string? mime, string? alt)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return null;
        if (trimmed.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            return CreateImageContent(trimmed, mime, null, null, alt, null, null);
        }
        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return CreateImageContent(null, mime, trimmed, null, alt, null, null);
        }
        if (HasImageExtension(trimmed) && !trimmed.Contains('\n'))
        {
            return CreateImageContent(null, mime, null, trimmed, alt, null, null);
        }
        if (LooksLikeImageBase64(trimmed, out var detectedMime))
        {
            return CreateImageContent(trimmed, mime ?? detectedMime, null, null, alt, null, null);
        }
        return null;
    }

    internal static AcpImageContent? CreateImageContent(
        string? rawData,
        string? mimeType,
        string? uri,
        string? filePath,
        string? altText,
        int? width,
        int? height)
    {
        string? b64 = null;
        var mime = string.IsNullOrWhiteSpace(mimeType) ? null : mimeType.Trim();
        if (!string.IsNullOrWhiteSpace(rawData))
        {
            var trimmed = rawData.Trim();
            if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = trimmed.IndexOf(',');
                if (comma > 5)
                {
                    var header = trimmed[5..comma];
                    var semi = header.IndexOf(';');
                    var headerMime = semi > 0 ? header[..semi] : header;
                    if (!string.IsNullOrWhiteSpace(headerMime)) mime ??= headerMime;
                    b64 = trimmed[(comma + 1)..].Trim();
                }
            }
            else
            {
                b64 = trimmed;
            }
        }

        var normalizedPath = string.IsNullOrWhiteSpace(filePath) ? null : filePath.Trim();
        var normalizedUri = string.IsNullOrWhiteSpace(uri) ? null : uri.Trim();
        if (normalizedPath is null && normalizedUri is not null
            && normalizedUri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(normalizedUri, UriKind.Absolute, out var parsedUri)
            && parsedUri.IsFile)
        {
            normalizedPath = parsedUri.LocalPath;
        }
        else if (normalizedPath is null && normalizedUri is not null && IsPlainLocalPathUri(normalizedUri))
        {
            normalizedPath = normalizedUri;
        }
        if (normalizedPath is not null && normalizedPath.StartsWith("~/", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                normalizedPath = Path.Combine(home, normalizedPath[2..]);
            }
        }

        if (b64 is null && normalizedPath is null && normalizedUri is null)
        {
            return null;
        }

        mime ??= InferImageMime(b64, normalizedPath ?? normalizedUri);
        return new AcpImageContent
        {
            Base64Data = b64,
            MimeType = mime,
            Uri = normalizedUri,
            FilePath = normalizedPath,
            AltText = string.IsNullOrWhiteSpace(altText) ? null : altText.Trim(),
            Width = width,
            Height = height,
        };
    }

    private static bool IsPlainLocalPathUri(string value)
    {
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || value.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }
        if (value.Length > 2
            && char.IsLetter(value[0])
            && value[1] == ':'
            && value[2] is '/' or '\\')
        {
            return true;
        }
        return !Uri.TryCreate(value, UriKind.Absolute, out var parsed) || parsed.IsFile;
    }

    private static bool LooksLikeImageBase64(string value, out string? mime)
    {
        mime = null;
        if (value.Length < 48) return false;
        if (value.StartsWith("iVBORw0KGgo", StringComparison.Ordinal)) { mime = "image/png"; return true; }
        if (value.StartsWith("/9j/", StringComparison.Ordinal)) { mime = "image/jpeg"; return true; }
        if (value.StartsWith("UklGR", StringComparison.Ordinal)) { mime = "image/webp"; return true; }
        if (value.StartsWith("R0lGOD", StringComparison.Ordinal)) { mime = "image/gif"; return true; }
        if (value.StartsWith("Qk", StringComparison.Ordinal) && value.Length >= 100 && IsBase64Text(value)) { mime = "image/bmp"; return true; }
        return false;
    }

    private static bool IsBase64Text(string value)
    {
        var checkLen = Math.Min(value.Length, 256);
        for (var i = 0; i < checkLen; i++)
        {
            var c = value[i];
            if (!char.IsLetterOrDigit(c) && c is not ('+' or '/' or '=' or '\r' or '\n'))
            {
                return false;
            }
        }
        return true;
    }

    private static string? InferImageMime(string? b64, string? pathOrUri)
    {
        if (!string.IsNullOrEmpty(b64) && ImageMimeSniffer.SniffFromBase64(b64) is { } sniffed)
        {
            return sniffed;
        }
        if (!string.IsNullOrEmpty(pathOrUri))
        {
            var clean = pathOrUri.Split('?', '#')[0];
            if (clean.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return "image/png";
            if (clean.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || clean.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)) return "image/jpeg";
            if (clean.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)) return "image/webp";
            if (clean.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) return "image/gif";
            if (clean.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)) return "image/bmp";
        }
        return null;
    }

    internal static bool HasImageExtension(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var clean = path.Trim().Split('?', '#')[0];
        return clean.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase);
    }

    internal static double? ExtractProgress(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        if (TryDouble(obj, "progress") is { } p)
        {
            if (p > 1.0 && p <= 100.0) p /= 100.0;
            return Math.Clamp(p, 0.0, 1.0);
        }
        if (TryDouble(obj, "percent") is { } pct)
        {
            return Math.Clamp(pct > 1.0 ? pct / 100.0 : pct, 0.0, 1.0);
        }
        if (TryInt(obj, "step") is { } step && TryInt(obj, "totalSteps") is > 0 and var total)
        {
            return Math.Clamp((double)step / total, 0.0, 1.0);
        }
        if (TryInt(obj, "partial_image_index") is { } pIdx && pIdx >= 0)
        {
            var pTotal = TryInt(obj, "partial_images") ?? 4;
            if (pTotal <= pIdx) pTotal = pIdx + 2;
            return Math.Clamp((pIdx + 1.0) / (pTotal + 1.0), 0.1, 0.92);
        }
        return null;
    }

    internal static double? ExtractAspectRatio(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        if (TryInt(obj, "width") is > 0 and var w && TryInt(obj, "height") is > 0 and var h)
        {
            return Math.Clamp((double)w / h, 0.35, 3.0);
        }
        var raw = TryStr(obj, "aspect_ratio") ?? TryStr(obj, "aspectRatio") ?? TryStr(obj, "size") ?? TryStr(obj, "dimensions");
        return TryParseAspectRatio(raw);
    }

    internal static double? TryParseAspectRatio(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().ToLowerInvariant();
        if (s == "square") return 1.0;
        if (s == "landscape") return 1.5;
        if (s == "portrait") return 0.75;
        var sepIdx = s.IndexOfAny([':', 'x', '×', '/']);
        if (sepIdx > 0 && sepIdx < s.Length - 1
            && double.TryParse(s[..sepIdx], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var a)
            && double.TryParse(s[(sepIdx + 1)..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var b)
            && a > 0 && b > 0)
        {
            return Math.Clamp(a / b, 0.35, 3.0);
        }
        return null;
    }

    internal static double? TryDouble(JsonElement? el, string prop) =>
        el is { ValueKind: JsonValueKind.Object } obj
        && obj.TryGetProperty(prop, out var v)
        && v.TryGetDouble(out var d)
            ? d
            : null;

    public static JsonArray BuildPromptBlocks(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments,
        IAcpDialect dialect,
        bool agentSupportsImages,
        bool agentSupportsAudio = false,
        bool agentSupportsEmbeddedContext = false)
    {
        var blocks = new JsonArray();
        var promptText = text;
        var extraRefs = new List<string>();

        if (attachments is { Count: > 0 })
        {
            foreach (var att in attachments)
            {
                if (att.Kind == "image")
                {
                    if (agentSupportsImages && !dialect.DropsPromptImages && !string.IsNullOrEmpty(att.Base64Data))
                    {
                        // Trust the actual image header over an extension-derived MIME type;
                        // strict agents reject payloads whose header disagrees with mimeType.
                        var mimeType = ImageMimeSniffer.SniffFromBase64(att.Base64Data) ?? att.MimeType ?? "image/png";
                        var imgObj = new JsonObject
                        {
                            ["type"] = "image",
                            ["data"] = att.Base64Data,
                            ["mimeType"] = mimeType,
                        };
                        AttachAnnotations(imgObj, att.Annotations);
                        blocks.Add((JsonNode)imgObj);
                    }
                    else if (!string.IsNullOrEmpty(att.Path))
                    {
                        extraRefs.Add(att.Path);
                    }

                    if (!string.IsNullOrEmpty(att.TextContent))
                    {
                        AppendEmbeddedOrFallbackContext(att, blocks, extraRefs, agentSupportsEmbeddedContext);
                    }
                }
                else if (att.Kind == "audio")
                {
                    if (agentSupportsAudio && !string.IsNullOrEmpty(att.Base64Data))
                    {
                        var audioObj = new JsonObject
                        {
                            ["type"] = "audio",
                            ["data"] = att.Base64Data,
                            ["mimeType"] = att.MimeType ?? "audio/wav",
                        };
                        AttachAnnotations(audioObj, att.Annotations);
                        blocks.Add((JsonNode)audioObj);
                    }
                    else if (!string.IsNullOrEmpty(att.Path))
                    {
                        extraRefs.Add(att.Path);
                    }
                }
                else if (att.Kind == "resource"
                    || (att.Kind == "file" && agentSupportsEmbeddedContext && !string.IsNullOrEmpty(att.TextContent)))
                {
                    if (agentSupportsEmbeddedContext && (!string.IsNullOrEmpty(att.TextContent) || !string.IsNullOrEmpty(att.Base64Data)))
                    {
                        var uri = ResolveResourceUri(att);
                        var innerRes = new JsonObject { ["uri"] = uri };
                        if (!string.IsNullOrEmpty(att.MimeType)) innerRes["mimeType"] = att.MimeType;
                        if (!string.IsNullOrEmpty(att.TextContent)) innerRes["text"] = att.TextContent;
                        else if (!string.IsNullOrEmpty(att.Base64Data)) innerRes["blob"] = att.Base64Data;
                        var resBlock = new JsonObject
                        {
                            ["type"] = "resource",
                            ["resource"] = innerRes,
                        };
                        AttachAnnotations(resBlock, att.Annotations);
                        blocks.Add((JsonNode)resBlock);
                    }
                    else if (!string.IsNullOrEmpty(att.TextContent))
                    {
                        AppendEmbeddedOrFallbackContext(att, blocks, extraRefs, agentSupportsEmbeddedContext: false);
                    }
                    else if (!string.IsNullOrEmpty(att.Path))
                    {
                        extraRefs.Add($"@{att.DisplayName}");
                    }
                }
                else if (att.Kind is "file" or "folder" && !string.IsNullOrEmpty(att.Path))
                {
                    if (dialect.LinksFileMentions)
                    {
                        var uri = att.Path.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                            ? att.Path
                            : new Uri(Path.GetFullPath(att.Path)).AbsoluteUri;
                        var name = string.IsNullOrEmpty(att.DisplayName)
                            ? Path.GetFileName(Path.TrimEndingDirectorySeparator(att.Path))
                            : Path.IsPathRooted(att.DisplayName)
                                ? Path.GetFileName(Path.TrimEndingDirectorySeparator(att.DisplayName))
                                : att.DisplayName;
                        if (string.IsNullOrEmpty(name)) name = att.Path;
                        var linkObj = new JsonObject
                        {
                            ["type"] = "resource_link",
                            ["name"] = name,
                            ["uri"] = uri,
                        };
                        if (!string.IsNullOrEmpty(att.MimeType)) linkObj["mimeType"] = att.MimeType;
                        AttachAnnotations(linkObj, att.Annotations);
                        blocks.Add((JsonNode)linkObj);
                    }
                    else
                    {
                        extraRefs.Add(FormatFileReference(att));
                    }
                }
            }
        }

        if (extraRefs.Count > 0)
        {
            promptText = string.IsNullOrWhiteSpace(promptText)
                ? string.Join(' ', extraRefs)
                : $"{promptText}\n\n{string.Join(' ', extraRefs)}";
        }

        blocks.Insert(0, new JsonObject
        {
            ["type"] = "text",
            ["text"] = promptText,
        });

        return blocks;
    }

    private static string ResolveResourceUri(AcpPromptAttachment att)
    {
        if (!string.IsNullOrEmpty(att.Path))
        {
            return att.Path.StartsWith("file://", StringComparison.OrdinalIgnoreCase) || att.Path.Contains("://", StringComparison.Ordinal)
                ? att.Path
                : new Uri(Path.GetFullPath(att.Path)).AbsoluteUri;
        }
        if (!string.IsNullOrEmpty(att.ContextSource) && att.ContextSource.Contains("://", StringComparison.Ordinal))
        {
            return att.ContextSource;
        }
        return $"file:///{Uri.EscapeDataString(string.IsNullOrEmpty(att.DisplayName) ? "context" : att.DisplayName)}";
    }

    private static void AppendEmbeddedOrFallbackContext(
        AcpPromptAttachment att,
        JsonArray blocks,
        List<string> extraRefs,
        bool agentSupportsEmbeddedContext)
    {
        var text = att.TextContent;
        if (string.IsNullOrEmpty(text)) return;

        var label = string.IsNullOrWhiteSpace(att.DisplayName) ? "attachment" : att.DisplayName.Trim();
        var source = string.IsNullOrWhiteSpace(att.ContextSource) ? null : att.ContextSource.Trim();

        if (agentSupportsEmbeddedContext)
        {
            var body = source is null ? text : $"Source: {source}\n\n{text}";
            var innerRes = new JsonObject
            {
                ["uri"] = ResolveResourceUri(att),
                ["mimeType"] = att.Kind == "image" ? "text/plain" : (att.MimeType ?? "text/plain"),
                ["text"] = body,
            };
            var resBlock = new JsonObject
            {
                ["type"] = "resource",
                ["resource"] = innerRes,
            };
            AttachAnnotations(resBlock, att.Annotations);
            blocks.Add((JsonNode)resBlock);
            return;
        }

        var header = source is null ? $"[Context: {label}]" : $"[Context: {label} ({source})]";
        extraRefs.Add($"{header}\n{text}");
    }

    private static string FormatFileReference(AcpPromptAttachment att)
    {
        var target = string.IsNullOrEmpty(att.DisplayName) ? att.Path : att.DisplayName;
        if (Path.IsPathRooted(target) || target.Any(char.IsWhiteSpace))
        {
            return target.Any(char.IsWhiteSpace) ? $"\"{target}\"" : target;
        }
        return $"@{target}";
    }

    private static void AttachAnnotations(JsonObject block, AcpContentAnnotations? annotations)
    {
        if (annotations is null) return;
        var ann = new JsonObject();
        if (annotations.Audience.Count > 0)
        {
            var aud = new JsonArray();
            foreach (var role in annotations.Audience) aud.Add((JsonNode)JsonValue.Create(role));
            ann["audience"] = aud;
        }
        if (annotations.Priority.HasValue) ann["priority"] = annotations.Priority.Value;
        if (annotations.LastModified.HasValue) ann["lastModified"] = annotations.LastModified.Value.ToString("O", CultureInfo.InvariantCulture);
        if (ann.Count > 0) block["annotations"] = ann;
    }

    private static void ReadSchemaEnumOptions(JsonElement schemaObj, List<AcpQuestionOption> target)
    {
        if (TryArr(schemaObj, "oneOf") is { } oneOf)
        {
            foreach (var item in oneOf.EnumerateArray())
            {
                var val = TryStr(item, "const");
                if (!string.IsNullOrEmpty(val))
                {
                    target.Add(new AcpQuestionOption
                    {
                        Id = val,
                        Label = TryStr(item, "title") ?? val,
                        Description = TryStr(item, "description"),
                    });
                }
            }
        }
        else if (TryArr(schemaObj, "enum") is { } enums)
        {
            var names = TryArr(schemaObj, "enumNames");
            var idx = 0;
            foreach (var e in enums.EnumerateArray())
            {
                var val = e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText();
                if (string.IsNullOrEmpty(val)) { idx++; continue; }
                string? label = null;
                if (names is { ValueKind: JsonValueKind.Array } nArr && idx < nArr.GetArrayLength())
                {
                    label = nArr[idx].GetString();
                }
                target.Add(new AcpQuestionOption { Id = val, Label = label ?? val });
                idx++;
            }
        }
    }

    private static void AddSelectOption(List<AcpConfigSelectOption> target, JsonElement entry, string? groupName)
    {
        if (entry.ValueKind != JsonValueKind.Object) return;
        var val = TryStr(entry, "value");
        if (string.IsNullOrEmpty(val)) return;
        target.Add(new AcpConfigSelectOption
        {
            Value = val,
            Name = TryStr(entry, "name") ?? val,
            Description = TryStr(entry, "description"),
            GroupName = groupName,
        });
    }

    internal static string? TryStr(JsonElement? el, string prop) =>
        el is { ValueKind: JsonValueKind.Object } obj
        && obj.TryGetProperty(prop, out var v)
        && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    internal static string? TryId(JsonElement? el, string prop)
    {
        if (el is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty(prop, out var v))
        {
            return null;
        }
        var raw = v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
        return NormalizeTaskId(raw);
    }

    public static string? NormalizeTaskId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Length > 1 && trimmed[0] == '#')
        {
            trimmed = trimmed[1..].Trim();
        }
        return trimmed.Length > 0 ? trimmed : null;
    }

    internal static string? NormalizeTaskStatus(string? rawStatus)
    {
        if (string.IsNullOrWhiteSpace(rawStatus)) return null;
        return rawStatus.Trim().ToLowerInvariant() switch
        {
            "done" or "skipped" or "complete" or "completed" or "closed" or "finished" or "resolved" => "completed",
            "in_progress" or "in-progress" or "inprogress" or "running" or "active" or "doing" or "working" or "started" => "in_progress",
            "failed" or "error" => "failed",
            "deleted" or "removed" or "cancelled" or "canceled" or "abandoned" => "deleted",
            "pending" or "todo" or "open" or "blocked" or "not_started" or "queued" => "pending",
            var other => other,
        };
    }

    private static void TryEnrichCreatedTaskFromOutput(AcpToolCallUpdate tc)
    {
        var info = TryExtractCreatedTaskInfo(tc);
        if (info is null) return;
        if (tc.WorkflowTasks.Count > 0)
        {
            var entry = tc.WorkflowTasks[0];
            if (string.IsNullOrWhiteSpace(entry.Id) && !string.IsNullOrWhiteSpace(info.Value.Id))
            {
                entry.Id = info.Value.Id;
            }
            if (string.IsNullOrWhiteSpace(entry.Content) && !string.IsNullOrWhiteSpace(info.Value.Subject))
            {
                entry.Content = info.Value.Subject;
            }
        }
        else if (!string.IsNullOrWhiteSpace(info.Value.Id) || !string.IsNullOrWhiteSpace(info.Value.Subject))
        {
            tc.WorkflowTasks =
            [
                new AcpPlanEntry
                {
                    Id = info.Value.Id,
                    Content = info.Value.Subject ?? "",
                    Status = "",
                },
            ];
        }
    }

    /// <summary>
    /// Extracts the server-assigned task ID (and optional subject) from a <c>TaskCreate</c> completion output
    /// (<c>rawOutput</c>, <c>stdout</c>, <c>textOutputs</c>, or dialect raw-response metadata).
    /// </summary>
    public static (string? Id, string? Subject)? TryExtractCreatedTaskInfo(AcpToolCallUpdate tc)
    {
        string? bestId = null;
        string? bestSubject = null;
        var toolCallId = string.IsNullOrWhiteSpace(tc.ToolCallId) ? null : tc.ToolCallId.Trim();

        void Merge((string? Id, string? Subject)? candidate)
        {
            if (candidate is null) return;
            if (bestId is null && !string.IsNullOrWhiteSpace(candidate.Value.Id))
            {
                bestId = candidate.Value.Id;
            }
            if (bestSubject is null && !string.IsNullOrWhiteSpace(candidate.Value.Subject))
            {
                bestSubject = candidate.Value.Subject;
            }
        }

        if (tc.RawOutput is { } rawOut)
        {
            Merge(ExtractCreatedTaskInfoFromJson(rawOut, toolCallId, depth: 0));
        }
        if (bestId is null && tc.Meta is { ValueKind: JsonValueKind.Object } meta)
        {
            if (TryObj(meta, "codebuddy.ai/rawResponse") is { } cbRaw)
            {
                Merge(ExtractCreatedTaskInfoFromJson(cbRaw, toolCallId, depth: 0));
            }
            if (bestId is null && TryObj(meta, "claudeCode") is { } ccMeta)
            {
                if (TryProp(ccMeta, "toolUseResult") is { } ccRes)
                {
                    Merge(ExtractCreatedTaskInfoFromJson(ccRes, toolCallId, depth: 0));
                }
                else if (TryProp(ccMeta, "rawResponse") is { } ccRaw)
                {
                    Merge(ExtractCreatedTaskInfoFromJson(ccRaw, toolCallId, depth: 0));
                }
            }
        }
        if (bestId is null && !string.IsNullOrWhiteSpace(tc.Stdout))
        {
            Merge(ExtractCreatedTaskInfoFromText(tc.Stdout, toolCallId));
        }
        if (bestId is null)
        {
            foreach (var text in tc.TextOutputs)
            {
                Merge(ExtractCreatedTaskInfoFromText(text, toolCallId));
                if (bestId is not null) break;
            }
        }

        return bestId is not null || bestSubject is not null ? (bestId, bestSubject) : null;
    }

    private static (string? Id, string? Subject)? ExtractCreatedTaskInfoFromJson(JsonElement el, string? toolCallId, int depth)
    {
        if (depth > 3) return null;
        if (el.ValueKind == JsonValueKind.String)
        {
            return ExtractCreatedTaskInfoFromText(el.GetString(), toolCallId);
        }
        if (el.ValueKind == JsonValueKind.Array)
        {
            string? id = null;
            string? subject = null;
            foreach (var item in el.EnumerateArray())
            {
                var found = ExtractCreatedTaskInfoFromJson(item, toolCallId, depth + 1);
                if (found is null) continue;
                id ??= found.Value.Id;
                subject ??= found.Value.Subject;
                if (id is not null) return (id, subject);
            }
            return subject is not null ? (null, subject) : null;
        }
        if (el.ValueKind != JsonValueKind.Object) return null;

        // Check nested "task" first so wrapper objects with request/call IDs don't shadow task.id.
        if (TryObj(el, "task") is { } taskObj)
        {
            var nested = ExtractCreatedTaskInfoFromJson(taskObj, toolCallId, depth + 1);
            if (nested is { Id: not null }) return nested;
        }

        var directId = FilterOutEchoedToolCallId(
            TryId(el, "taskId") ?? TryId(el, "task_id") ?? TryId(el, "id"),
            toolCallId);
        var directSubject = TryStr(el, "subject") ?? TryStr(el, "title");
        if (directId is not null)
        {
            return (directId, string.IsNullOrWhiteSpace(directSubject) ? null : directSubject.Trim());
        }

        foreach (var nestedProp in NestedTaskPayloadProps)
        {
            if (TryProp(el, nestedProp) is { ValueKind: JsonValueKind.Object or JsonValueKind.Array } child)
            {
                var nested = ExtractCreatedTaskInfoFromJson(child, toolCallId, depth + 1);
                if (nested is { Id: not null })
                {
                    return (nested.Value.Id, nested.Value.Subject ?? directSubject);
                }
            }
        }

        foreach (var textProp in TaskOutputTextProps)
        {
            if (TryStr(el, textProp) is { Length: > 0 } str)
            {
                var parsed = ExtractCreatedTaskInfoFromText(str, toolCallId);
                if (parsed is { Id: not null })
                {
                    return (parsed.Value.Id, parsed.Value.Subject ?? directSubject);
                }
            }
        }

        return !string.IsNullOrWhiteSpace(directSubject) ? (null, directSubject.Trim()) : null;
    }

    private static readonly string[] NestedTaskPayloadProps = ["data", "result", "payload", "toolUseResult"];
    private static readonly string[] TaskOutputTextProps = ["text", "content", "output", "message", "result"];

    private static (string? Id, string? Subject)? ExtractCreatedTaskInfoFromText(string? text, string? toolCallId)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();

        if (trimmed[0] == '{' || trimmed[0] == '[')
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var fromJson = ExtractCreatedTaskInfoFromJson(doc.RootElement, toolCallId, depth: 0);
                if (fromJson is { Id: not null }) return fromJson;
            }
            catch (JsonException)
            {
                // Not valid JSON; fall through to text regex patterns.
            }
        }

        var m = CreatedTaskPrefixRegex().Match(trimmed);
        if (m.Success)
        {
            var id = FilterOutEchoedToolCallId(NormalizeTaskId(m.Groups[1].Value), toolCallId);
            var subject = m.Groups[2].Success ? m.Groups[2].Value.Trim() : null;
            if (id is not null) return (id, string.IsNullOrWhiteSpace(subject) ? null : subject);
        }

        m = CreatedTaskVerbFirstRegex().Match(trimmed);
        if (m.Success)
        {
            var id = FilterOutEchoedToolCallId(NormalizeTaskId(m.Groups[1].Value), toolCallId);
            var subject = m.Groups[2].Success ? m.Groups[2].Value.Trim() : null;
            if (id is not null) return (id, string.IsNullOrWhiteSpace(subject) ? null : subject);
        }

        m = CreatedTaskCjkRegex().Match(trimmed);
        if (m.Success)
        {
            var rawId = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            var id = FilterOutEchoedToolCallId(NormalizeTaskId(rawId), toolCallId);
            var subject = m.Groups[3].Success ? m.Groups[3].Value.Trim() : null;
            if (id is not null) return (id, string.IsNullOrWhiteSpace(subject) ? null : subject);
        }

        m = CreatedTaskIdFieldRegex().Match(trimmed);
        if (m.Success)
        {
            var id = FilterOutEchoedToolCallId(NormalizeTaskId(m.Groups[1].Value), toolCallId);
            if (id is not null) return (id, null);
        }

        return null;
    }

    private static string? FilterOutEchoedToolCallId(string? id, string? toolCallId)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (toolCallId is not null
            && string.Equals(id, toolCallId, StringComparison.OrdinalIgnoreCase)
            && !id.All(char.IsDigit))
        {
            return null;
        }
        return id;
    }

    [GeneratedRegex(@"(?i)\btask\s+#?(\d+)\s+(?:was\s+)?created(?:\s+successfully)?(?:\s*[:：-]\s*([^\r\n]+))?", RegexOptions.CultureInvariant)]
    private static partial Regex CreatedTaskPrefixRegex();

    [GeneratedRegex(@"(?i)\bcreated\s+task\s+#?(\d+)\b(?:\s*[:：-]\s*([^\r\n]+))?", RegexOptions.CultureInvariant)]
    private static partial Regex CreatedTaskVerbFirstRegex();

    [GeneratedRegex(@"(?:(?:已创建|创建)任务\s*#?(\d+)|任务\s*#?(\d+)\s*(?:创建成功|已创建))(?:\s*[:：-]\s*([^\r\n]+))?", RegexOptions.CultureInvariant)]
    private static partial Regex CreatedTaskCjkRegex();

    [GeneratedRegex(@"(?i)\btask[_\s]?id\s*[:=]\s*""?#?([A-Za-z0-9_-]+)""?", RegexOptions.CultureInvariant)]
    private static partial Regex CreatedTaskIdFieldRegex();

    internal static int? TryInt(JsonElement? el, string prop) =>
        el is { ValueKind: JsonValueKind.Object } obj
        && obj.TryGetProperty(prop, out var v)
        && v.ValueKind == JsonValueKind.Number
        && v.TryGetInt32(out var n)
            ? n
            : null;

    internal static long? TryLong(JsonElement? el, string prop) =>
        el is { ValueKind: JsonValueKind.Object } obj
        && obj.TryGetProperty(prop, out var v)
        && v.ValueKind == JsonValueKind.Number
        && v.TryGetInt64(out var n)
            ? n
            : null;

    internal static bool? TryBool(JsonElement? el, string prop) =>
        el is { ValueKind: JsonValueKind.Object } obj
        && obj.TryGetProperty(prop, out var v)
        && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    internal static JsonElement? TryObj(JsonElement? el, string prop) =>
        el is { ValueKind: JsonValueKind.Object } obj
        && obj.TryGetProperty(prop, out var v)
        && v.ValueKind == JsonValueKind.Object
            ? v
            : null;

    internal static JsonElement? TryArr(JsonElement? el, string prop) =>
        el is { ValueKind: JsonValueKind.Object } obj
        && obj.TryGetProperty(prop, out var v)
        && v.ValueKind == JsonValueKind.Array
            ? v
            : null;

    internal static JsonElement? TryClone(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object
        && el.TryGetProperty(prop, out var v)
        && v.ValueKind != JsonValueKind.Null
            ? v.Clone()
            : null;

    private static bool HasNonNull(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var v) && v.ValueKind != JsonValueKind.Null;

    internal static void AddUniqueTargetSubagentId(AcpToolCallUpdate tc, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var trimmed = id.Trim();
        if (!tc.TargetSubagentIds.Contains(trimmed, StringComparer.Ordinal))
        {
            tc.TargetSubagentIds.Add(trimmed);
        }
    }

    internal static bool HasCodexSubagentContext(AcpToolCallUpdate tc)
    {
        if (tc.TargetSubagentIds.Count > 0 || tc.SubagentStates.Count > 0 || !string.IsNullOrWhiteSpace(tc.SubagentChildSessionId))
        {
            return true;
        }
        if (tc.RawInput is { ValueKind: JsonValueKind.Object } ri)
        {
            return HasNonNull(ri, "senderThreadId")
                || HasNonNull(ri, "sender_thread_id")
                || HasNonNull(ri, "receiverThreadIds")
                || HasNonNull(ri, "receiver_thread_ids")
                || HasNonNull(ri, "agentsStates")
                || HasNonNull(ri, "agents_states")
                || HasNonNull(ri, "agentThreadId")
                || HasNonNull(ri, "agent_thread_id")
                || HasNonNull(ri, "agent_id")
                || HasNonNull(ri, "agentId")
                || HasNonNull(ri, "agent_ids")
                || HasNonNull(ri, "agentIds");
        }
        return false;
    }

    private static void ExtractCodexSubagentMetadata(JsonElement obj, AcpToolCallUpdate tc)
    {
        var singleId = TryStr(obj, "agentThreadId")
            ?? TryStr(obj, "agent_thread_id")
            ?? TryStr(obj, "subagentSessionId")
            ?? TryStr(obj, "subagent_session_id")
            ?? TryStr(obj, "childSessionId")
            ?? TryStr(obj, "child_session_id")
            ?? TryStr(obj, "agent_id")
            ?? TryStr(obj, "agentId");
        if (!string.IsNullOrWhiteSpace(singleId))
        {
            tc.SubagentChildSessionId ??= singleId;
            AddUniqueTargetSubagentId(tc, singleId);
        }

        if ((TryArr(obj, "receiverThreadIds") ?? TryArr(obj, "receiver_thread_ids")) is { } receivers)
        {
            foreach (var entry in receivers.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { Length: > 0 } id)
                {
                    tc.SubagentChildSessionId ??= id;
                    AddUniqueTargetSubagentId(tc, id);
                }
            }
        }

        if ((TryObj(obj, "agentsStates") ?? TryObj(obj, "agents_states")) is { } statesObj)
        {
            foreach (var prop in statesObj.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(prop.Name) || prop.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                AddUniqueTargetSubagentId(tc, prop.Name);
                tc.SubagentChildSessionId ??= prop.Name;
                var status = TryStr(prop.Value, "status");
                var message = TryStr(prop.Value, "message") ?? TryStr(prop.Value, "error");
                var existing = tc.SubagentStates.FirstOrDefault(s => string.Equals(s.AgentId, prop.Name, StringComparison.Ordinal));
                if (existing is null)
                {
                    tc.SubagentStates.Add(new AcpSubagentStatusSnapshot
                    {
                        AgentId = prop.Name,
                        Status = status,
                        Message = message,
                    });
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(status)) existing.Status = status;
                    if (!string.IsNullOrWhiteSpace(message)) existing.Message = message;
                }
            }
        }
    }

    private static void ExtractCodexTargetIdsFromInput(AcpToolCallUpdate tc)
    {
        if (tc.RawInput is not { ValueKind: JsonValueKind.Object } ri) return;

        foreach (var singleKey in new[] { "id", "agent_id", "agentId", "target_id", "targetId", "agentThreadId", "agent_thread_id", "thread_id", "threadId" })
        {
            if (TryStr(ri, singleKey) is { Length: > 0 } singleId)
            {
                AddUniqueTargetSubagentId(tc, singleId);
                tc.SubagentChildSessionId ??= singleId;
            }
        }

        foreach (var arrayKey in new[] { "ids", "agent_ids", "agentIds", "receiverThreadIds", "receiver_thread_ids" })
        {
            if (TryArr(ri, arrayKey) is not { } arr) continue;
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id)
                {
                    AddUniqueTargetSubagentId(tc, id);
                    tc.SubagentChildSessionId ??= id;
                }
            }
        }
    }

    internal static string? FirstLineTruncated(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var firstLine = text.Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(firstLine)) return null;
        return firstLine.Length > maxChars ? firstLine[..maxChars] + "…" : firstLine;
    }

    /// <summary>Parses an ACP v2 <c>subagent_update</c> notification payload.</summary>
    public static AcpSubagentUpdate? ParseSubagentUpdate(JsonElement upd, string? parentSessionId = null)
    {
        var childSessionId = TryStr(upd, "sessionId");
        if (string.IsNullOrWhiteSpace(childSessionId)) return null;

        var result = new AcpSubagentUpdate
        {
            ChildSessionId = childSessionId,
            ParentSessionId = parentSessionId,
            Title = TryStr(upd, "title"),
            Description = TryStr(upd, "description"),
            WorkingDirectory = TryStr(upd, "cwd"),
        };

        if (TryObj(upd, "state") is { } stateObj)
        {
            ApplyStateSnapshot(result, stateObj);
        }

        if (TryObj(upd, "capabilities") is { } capsObj && capsObj.TryGetProperty("cancel", out var cancelEl))
        {
            result.CanCancel = cancelEl.ValueKind != JsonValueKind.Null;
        }

        return result;
    }

    /// <summary>Parses an ACP v1 AIR <c>subagent_spawned</c> notification payload.</summary>
    public static AcpSubagentUpdate? ParseSubagentSpawned(JsonElement upd, string? parentSessionId = null)
    {
        var childSessionId = TryStr(upd, "subagentSessionId") ?? TryStr(upd, "sessionId");
        if (string.IsNullOrWhiteSpace(childSessionId)) return null;

        return new AcpSubagentUpdate
        {
            ChildSessionId = childSessionId,
            ParentSessionId = parentSessionId,
            Title = TryStr(upd, "name") ?? TryStr(upd, "title"),
            Prompt = TryStr(upd, "task") ?? TryStr(upd, "prompt"),
            State = "running",
        };
    }

    /// <summary>Parses an ACP v1 AIR <c>subagent_state_update</c> notification payload.</summary>
    public static AcpSubagentUpdate? ParseSubagentStateUpdate(JsonElement upd, string? parentSessionId = null)
    {
        var childSessionId = TryStr(upd, "subagentSessionId") ?? TryStr(upd, "sessionId");
        if (string.IsNullOrWhiteSpace(childSessionId)) return null;

        return new AcpSubagentUpdate
        {
            ChildSessionId = childSessionId,
            ParentSessionId = parentSessionId,
            State = TryStr(upd, "state"),
        };
    }

    /// <summary>Parses an ACP v2 <c>state_update</c> arriving on a child subagent session.</summary>
    public static AcpSubagentUpdate? ParseChildStateUpdate(JsonElement upd, string childSessionId)
    {
        if (string.IsNullOrWhiteSpace(childSessionId)) return null;
        var state = TryStr(upd, "state");
        if (string.IsNullOrWhiteSpace(state)) return null;

        var result = new AcpSubagentUpdate
        {
            ChildSessionId = childSessionId,
        };
        ApplyStateSnapshot(result, upd);
        return result;
    }

    private static void ApplyStateSnapshot(AcpSubagentUpdate target, JsonElement stateObj)
    {
        target.State = TryStr(stateObj, "state");
        target.StopReason = TryStr(stateObj, "stopReason");
        target.ErrorMessage = TryStr(TryObj(stateObj, "error"), "message") ?? TryStr(stateObj, "error");
    }

    /// <summary>Parses an ACP v2 <c>session_message</c> or <c>session_message_chunk</c> notification payload.</summary>
    public static AcpSessionMessageUpdate? ParseSessionMessage(string kind, JsonElement upd)
    {
        var messageId = TryStr(upd, "messageId") ?? "";
        var isChunk = string.Equals(kind, "session_message_chunk", StringComparison.Ordinal);
        string? text = null;

        if (isChunk)
        {
            if (TryObj(upd, "content") is { } block)
            {
                text = ExtractContentBlockText(block);
            }
        }
        else if (TryArr(upd, "content") is { } contentArr)
        {
            var sb = new StringBuilder();
            foreach (var block in contentArr.EnumerateArray())
            {
                var part = ExtractContentBlockText(block);
                if (!string.IsNullOrEmpty(part))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(part);
                }
            }
            if (sb.Length > 0) text = sb.ToString();
        }
        else if (TryObj(upd, "content") is { } singleBlock)
        {
            text = ExtractContentBlockText(singleBlock);
        }

        var sender = TryStr(upd, "senderSessionId");
        var recipient = TryStr(upd, "recipientSessionId");
        if (string.IsNullOrEmpty(messageId) && string.IsNullOrEmpty(sender) && string.IsNullOrEmpty(recipient) && string.IsNullOrEmpty(text))
        {
            return null;
        }

        return new AcpSessionMessageUpdate
        {
            MessageId = messageId,
            SenderSessionId = sender,
            RecipientSessionId = recipient,
            Text = text,
            IsChunk = isChunk,
        };
    }

    /// <summary>
    /// Extracts the underlying Codex thread id from a <c>codex-acp</c> child session id of the form
    /// <c>&lt;encodedRoot&gt;:subagent:&lt;encodedThreadId&gt;</c> (or <c>&lt;threadId&gt;:generation:&lt;n&gt;</c>).
    /// </summary>
    public static string? TryExtractCodexSubagentThreadId(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        const string marker = ":subagent:";
        var idx = sessionId.IndexOf(marker, StringComparison.Ordinal);
        if (idx >= 0)
        {
            var tail = sessionId[(idx + marker.Length)..];
            if (tail.Length == 0) return null;
            try
            {
                var decoded = Uri.UnescapeDataString(tail);
                return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
            }
            catch (UriFormatException)
            {
                return tail;
            }
        }

        const string genMarker = ":generation:";
        var genIdx = sessionId.IndexOf(genMarker, StringComparison.Ordinal);
        if (genIdx > 0)
        {
            return sessionId[..genIdx];
        }

        return null;
    }
}
