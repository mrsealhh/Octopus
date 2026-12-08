using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Skills;

namespace Octopus.App.Plugins;

/// <summary>One <c>@mention</c> suggestion returned by a plugin context provider (<c>contributes.contextProviders</c>).</summary>
public sealed record PluginContextSuggestion(
    string ProviderId,
    string Trigger,
    string ItemId,
    string Label,
    string? Detail,
    string? Badge,
    string PluginName);

/// <summary>Result of evaluating all enabled plugins' tool approval hooks (<c>contributes.approvalHooks</c>).</summary>
public sealed record PluginApprovalVerdict(
    string? Decision,
    string? Reason,
    string? PluginName)
{
    public static readonly PluginApprovalVerdict None = new(null, null, null);
    public bool IsDeny => string.Equals(Decision, "deny", StringComparison.OrdinalIgnoreCase);
    public bool IsAsk => string.Equals(Decision, "ask", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Bridges agent sessions, <c>@mention</c> context providers, tool-approval guardrails, and plugin-bundled skills
/// between the Octopus host and enabled plugins.
/// </summary>
public sealed class PluginAgentBridge(
    PluginManager manager,
    IProjectService? projects = null,
    ITabContentRegistry? tabs = null)
{
    private static readonly TimeSpan ContextQueryTimeout = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan ContextResolveTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ApprovalHookTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Raised when an ACP agent session connects/starts.</summary>
    public event EventHandler<JsonObject>? SessionStarted;
    /// <summary>Raised when an ACP agent session closes/disposes.</summary>
    public event EventHandler<JsonObject>? SessionEnded;
    /// <summary>Raised when an ACP agent session changes state, workflow phase, or pending approval status.</summary>
    public event EventHandler<JsonObject>? SessionStateChanged;
    /// <summary>Raised when a prompt turn starts in an agent session.</summary>
    public event EventHandler<JsonObject>? TurnStarted;
    /// <summary>Raised when a prompt turn completes or is cancelled.</summary>
    public event EventHandler<JsonObject>? TurnFinished;
    /// <summary>Raised when a tool call is observed in an agent session.</summary>
    public event EventHandler<JsonObject>? ToolCalled;

    // ---------------------------------------------------------------- session lifecycle notifications

    public void NotifySessionStarted(string itemId, string agentId, string agentName, string? title, string? workingDirectory) =>
        SessionStarted?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["agentName"] = agentName,
            ["title"] = title,
            ["workingDirectory"] = workingDirectory,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        });

    public void NotifySessionEnded(string itemId, string agentId, string? reason = null) =>
        SessionEnded?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["reason"] = reason,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        });

    public void NotifySessionStateChanged(
        string itemId,
        string agentId,
        string state,
        string? phase = null,
        string? statusDetail = null,
        string? activeTool = null,
        bool isWaitingApproval = false) =>
        SessionStateChanged?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["state"] = state,
            ["phase"] = phase,
            ["statusDetail"] = statusDetail,
            ["activeTool"] = activeTool,
            ["isWaitingApproval"] = isWaitingApproval,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        });

    public void NotifyTurnStarted(string itemId, string agentId, string? modelId) =>
        TurnStarted?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["modelId"] = modelId,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        });

    public void NotifyTurnFinished(string itemId, string agentId, string? stopReason, bool cancelled, double durationSeconds, long totalTokens, string? error = null) =>
        TurnFinished?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["stopReason"] = stopReason,
            ["cancelled"] = cancelled,
            ["durationSeconds"] = Math.Round(durationSeconds, 2),
            ["totalTokens"] = totalTokens,
            ["error"] = error,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        });

    public void NotifyToolCalled(string itemId, string agentId, string toolName, string? toolKind, string? status) =>
        ToolCalled?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["toolName"] = toolName,
            ["toolKind"] = toolKind,
            ["status"] = status,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        });

    // ---------------------------------------------------------------- session listing & control

    public JsonArray ListSessionsJson()
    {
        var arr = new JsonArray();
        if (tabs is null) return arr;

        var activeItemId = projects?.Current?.ActiveItemId;
        foreach (var vm in tabs.GetOpenAgentGuis())
        {
            var itemId = ((ICollabSessionBridge)vm).ItemId;
            JsonNode node;
            try
            {
                node = SessionJson(vm, string.Equals(itemId, activeItemId, StringComparison.Ordinal));
            }
            catch (Exception ex)
            {
                // One broken session must not blank the whole dashboard: show it with whatever is safe to read.
                node = new JsonObject
                {
                    ["itemId"] = itemId,
                    ["agentId"] = vm.AgentId,
                    ["agentName"] = vm.AgentName,
                    ["title"] = vm.AgentName,
                    ["state"] = "error",
                    ["statusDetail"] = ex.Message,
                };
            }
            arr.Add(node);
        }
        return arr;
    }

    public JsonObject? ActiveSessionJson()
    {
        if (tabs is null || projects?.Current?.ActiveItemId is not { Length: > 0 } activeId) return null;
        var vm = tabs.GetOpenAgentGuis().FirstOrDefault(v => string.Equals(((ICollabSessionBridge)v).ItemId, activeId, StringComparison.Ordinal));
        return vm is null ? null : SessionJson(vm, isActive: true);
    }

    public async Task<bool> SendPromptAsync(string itemId, string prompt, CancellationToken ct = default)
    {
        if (tabs is null || string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(prompt)) return false;
        var vm = tabs.GetOpenAgentGuis().FirstOrDefault(v => string.Equals(((ICollabSessionBridge)v).ItemId, itemId, StringComparison.Ordinal));
        if (vm is not ICollabSessionBridge bridge) return false;
        return await bridge.DeliverCollabPromptAsync(prompt, cancellationToken: ct).ConfigureAwait(false);
    }

    public async Task<bool> CancelSessionAsync(string itemId)
    {
        if (tabs is null || string.IsNullOrWhiteSpace(itemId)) return false;
        var vm = tabs.GetOpenAgentGuis().FirstOrDefault(v => string.Equals(((ICollabSessionBridge)v).ItemId, itemId, StringComparison.Ordinal));
        if (vm is not ICollabSessionBridge bridge) return false;
        await bridge.CancelActiveTurnAsync().ConfigureAwait(false);
        return true;
    }

    public JsonObject AppendDraft(
        string? itemId,
        string targetPolicy,
        string? text,
        IReadOnlyList<AcpPromptAttachment> attachments,
        bool focus)
    {
        if (tabs is null)
        {
            throw new PluginApiException("Unavailable", "Agent tabs are not available.");
        }

        var openGuis = tabs.GetOpenAgentGuis();
        var needsImages = attachments.Any(static a => a.Kind == "image");
        AgentGuiTabViewModel? target = null;

        if (!string.IsNullOrWhiteSpace(itemId))
        {
            target = openGuis.FirstOrDefault(v => string.Equals(((ICollabSessionBridge)v).ItemId, itemId, StringComparison.Ordinal))
                ?? throw new PluginApiException("NotFound", $"Agent session \"{itemId}\" is not an open local GUI session.");
        }
        else if (string.Equals(targetPolicy, "mostRecent", StringComparison.Ordinal))
        {
            var localGuis = openGuis.Where(static v => v.SupportsPluginDraft).ToList();
            if (localGuis.Count == 0)
            {
                throw new PluginApiException("NotFound", "No open local GUI agent session is available to receive the draft.");
            }

            var activeId = projects?.Current?.ActiveItemId;
            var eligible = needsImages
                ? localGuis.Where(static v => v.Composer.SupportsImageAttachments).ToList()
                : localGuis;
            if (eligible.Count == 0)
            {
                throw new PluginApiException("Unsupported", "No open local GUI agent session supports image attachments.");
            }

            target = (!string.IsNullOrEmpty(activeId)
                    ? eligible.FirstOrDefault(v => string.Equals(((ICollabSessionBridge)v).ItemId, activeId, StringComparison.Ordinal))
                    : null)
                ?? eligible.OrderByDescending(static v => v.LastInteractionAt).First();
        }
        else
        {
            var activeId = projects?.Current?.ActiveItemId;
            if (!string.IsNullOrEmpty(activeId))
            {
                target = openGuis.FirstOrDefault(v => string.Equals(((ICollabSessionBridge)v).ItemId, activeId, StringComparison.Ordinal));
            }
            if (target is null)
            {
                throw new PluginApiException("NotFound", "The active tab is not an open local GUI agent session.");
            }
        }

        var (ok, errorCode, errorMessage, attachmentIds) = target.TryAppendPluginDraft(text, attachments);
        if (!ok)
        {
            throw new PluginApiException(errorCode ?? "InvalidArgument", errorMessage ?? "Could not append to the target draft.");
        }

        var targetItemId = ((ICollabSessionBridge)target).ItemId;
        if (focus)
        {
            projects?.ActivateItem(targetItemId);
        }

        var idArray = new JsonArray();
        foreach (var id in attachmentIds) idArray.Add((JsonNode)JsonValue.Create(id));
        return new JsonObject
        {
            ["itemId"] = targetItemId,
            ["attachmentIds"] = idArray,
            ["preservedExistingDraft"] = true,
        };
    }

    private static JsonObject SessionJson(AgentGuiTabViewModel vm, bool isActive)
    {
        var bridge = (ICollabSessionBridge)vm;
        var workflowTotal = vm.WorkflowTasks.Count;
        var workflowDone = workflowTotal == 0 ? 0 : vm.WorkflowTasks.Count(static t => t.IsCompleted);
        var subagentCount = vm.Subagents.Count;
        var runningSubagents = subagentCount == 0 ? 0 : vm.Subagents.Count(static s => s.IsRunning);
        var shellCount = vm.BackgroundShells.Count;
        var runningShells = shellCount == 0 ? 0 : vm.BackgroundShells.Count(static s => s.IsRunning);
        return new JsonObject
        {
            ["itemId"] = bridge.ItemId,
            ["agentId"] = vm.AgentId,
            ["agentName"] = vm.AgentName,
            ["title"] = bridge.DisplayTitle,
            ["state"] = vm.State.ToString().ToLowerInvariant(),
            ["workingDirectory"] = vm.WorkingDirectory,
            ["isActive"] = isActive,
            ["isTurnActive"] = vm.IsTurnActive,
            ["supportsImageAttachments"] = vm.Composer.SupportsImageAttachments,
            ["supportsDraft"] = vm.SupportsPluginDraft,
            ["lastActiveAt"] = vm.LastInteractionAt.ToUnixTimeMilliseconds(),
            ["projectId"] = vm.DashboardProjectId,
            ["projectName"] = vm.DashboardProjectName,
            ["branch"] = vm.DashboardBranch,
            ["modelId"] = vm.DashboardModelId,
            ["phase"] = vm.CurrentPhase.ToString().ToLowerInvariant(),
            ["phaseLabel"] = vm.CurrentPhaseLabel,
            ["statusDetail"] = vm.StatusDetail,
            ["turnStartedAt"] = vm.DashboardTurnStartedAt?.ToUnixTimeMilliseconds(),
            ["turnCount"] = vm.SessionTurnCount,
            ["durationMs"] = vm.SessionDurationMs,
            ["activeTool"] = vm.DashboardActiveTool,
            ["toolCalls"] = vm.SessionToolCalls,
            ["failedToolCalls"] = vm.SessionFailedToolCalls,
            ["workflowDone"] = workflowDone,
            ["workflowTotal"] = workflowTotal,
            ["activeWorkflowTask"] = vm.ActiveWorkflowTaskTitle,
            ["subagentCount"] = subagentCount,
            ["runningSubagentCount"] = runningSubagents,
            ["backgroundShellCount"] = shellCount,
            ["runningBackgroundShellCount"] = runningShells,
            ["collabTaskId"] = vm.DashboardCollabTaskId,
            ["collabThreadId"] = vm.DashboardCollabThreadId,
            ["hasCollabTopology"] = vm.HasCollabTopology,
            ["bubbledApprovalCount"] = vm.BubbledApprovals.Count,
            ["pendingApproval"] = vm.DashboardPendingApprovalJson(),
            ["totalTokens"] = vm.SessionTotalTokens,
            ["estimatedCostUsd"] = vm.SessionCostUsd,
            ["contextUsed"] = vm.ContextUsed,
            ["contextSize"] = vm.ContextSize,
        };
    }

    // ---------------------------------------------------------------- @mention context providers

    public IReadOnlyList<(PluginHost Host, ContextProviderContribution Provider)> GetContextProviders()
    {
        var list = new List<(PluginHost, ContextProviderContribution)>();
        foreach (var host in ActiveHosts())
        {
            if (!host.Grants.Has("agents.context")) continue;
            foreach (var p in host.Manifest.Contributes.ContextProviders)
            {
                list.Add((host, p));
            }
        }
        return list;
    }

    public async Task<IReadOnlyList<PluginContextSuggestion>> QueryContextAsync(
        string query,
        string? projectPath,
        string? agentId,
        CancellationToken ct = default)
    {
        var results = new List<PluginContextSuggestion>();
        var trimmed = query.Trim();

        foreach (var (host, provider) in GetContextProviders())
        {
            // Match either empty query (show top items), trigger prefix ("jira" / "jira:123" / "jira bug"), or partial trigger.
            string subQuery;
            if (string.IsNullOrEmpty(trimmed))
            {
                subQuery = "";
            }
            else if (trimmed.StartsWith(provider.Trigger + ":", StringComparison.OrdinalIgnoreCase))
            {
                subQuery = trimmed[(provider.Trigger.Length + 1)..].Trim();
            }
            else if (trimmed.StartsWith(provider.Trigger + " ", StringComparison.OrdinalIgnoreCase))
            {
                subQuery = trimmed[(provider.Trigger.Length + 1)..].Trim();
            }
            else if (provider.Trigger.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                subQuery = "";
            }
            else
            {
                continue;
            }

            var active = await manager.EnsureActiveAsync(host.Id, ct).ConfigureAwait(false);
            if (active is null || !active.Providers.Contains(("contextProvider", provider.Id))) continue;

            try
            {
                var ctx = new JsonObject { ["projectPath"] = projectPath, ["agentId"] = agentId };
                var json = await active.InvokeAsync(
                    $"agent.context.query:{provider.Id}",
                    new JsonArray(JsonValue.Create(subQuery), ctx),
                    ContextQueryTimeout,
                    ct).ConfigureAwait(false);
                if (JsonNode.Parse(json) is not JsonArray arr) continue;

                var pluginName = PluginWorkbench.NameOf(active);
                foreach (var node in arr)
                {
                    if (node is not JsonObject item) continue;
                    var itemId = item["id"]?.GetValue<string>();
                    var label = item["label"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(label)) continue;
                    results.Add(new PluginContextSuggestion(
                        provider.Id,
                        provider.Trigger,
                        itemId,
                        label,
                        item["detail"]?.GetValue<string>(),
                        item["badge"]?.GetValue<string>() ?? $"@{provider.Trigger}",
                        pluginName));
                    if (results.Count >= 12) return results;
                }
            }
            catch (Exception ex) when (ex is PluginInvokeException or TimeoutException or OperationCanceledException or JsonException)
            {
                active.Write(PluginLogLevel.Warn, $"contextProvider.query {provider.Id}: {ex.Message}");
            }
        }
        return results;
    }

    public async Task<string?> ResolveContextAsync(
        string providerId,
        string itemId,
        string? projectPath,
        string? agentId,
        CancellationToken ct = default)
    {
        var match = GetContextProviders().FirstOrDefault(p => string.Equals(p.Provider.Id, providerId, StringComparison.Ordinal));
        if (match.Host is null) return null;

        var active = await manager.EnsureActiveAsync(match.Host.Id, ct).ConfigureAwait(false);
        if (active is null || !active.Providers.Contains(("contextProvider", providerId))) return null;

        try
        {
            var ctx = new JsonObject { ["projectPath"] = projectPath, ["agentId"] = agentId };
            var json = await active.InvokeAsync(
                $"agent.context.resolve:{providerId}",
                new JsonArray(JsonValue.Create(itemId), ctx),
                ContextResolveTimeout,
                ct).ConfigureAwait(false);
            var node = JsonNode.Parse(json);
            if (node is JsonValue v && v.TryGetValue<string>(out var rawText) && !string.IsNullOrWhiteSpace(rawText))
            {
                return $"\n\n<plugin_context provider=\"{providerId}\" item=\"{itemId}\">\n{rawText}\n</plugin_context>";
            }
            if (node is JsonObject obj && obj["content"]?.GetValue<string>() is { Length: > 0 } content)
            {
                var title = obj["title"]?.GetValue<string>() ?? itemId;
                return $"\n\n<plugin_context provider=\"{providerId}\" title=\"{title}\">\n{content}\n</plugin_context>";
            }
        }
        catch (Exception ex) when (ex is PluginInvokeException or TimeoutException or OperationCanceledException or JsonException)
        {
            active.Write(PluginLogLevel.Warn, $"contextProvider.resolve {providerId}: {ex.Message}");
        }
        return null;
    }

    // ---------------------------------------------------------------- tool approval hooks (guardrails / audit)

    public async Task<PluginApprovalVerdict> EvaluateApprovalHooksAsync(
        string itemId,
        string agentId,
        string? projectPath,
        string? toolTitle,
        string? toolKind,
        string? rawInputJson,
        CancellationToken ct = default)
    {
        PluginApprovalVerdict? askVerdict = null;
        var req = new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["projectPath"] = projectPath,
            ["title"] = toolTitle,
            ["kind"] = toolKind,
            ["input"] = rawInputJson,
        };

        foreach (var host in ActiveHosts())
        {
            if (!host.Grants.Has("agents.approval")) continue;
            if (host.Manifest.Contributes.ApprovalHooks.Count == 0) continue;

            var active = await manager.EnsureActiveAsync(host.Id, ct).ConfigureAwait(false);
            if (active is null) continue;

            foreach (var hook in host.Manifest.Contributes.ApprovalHooks)
            {
                if (!active.Providers.Contains(("approvalHook", hook.Id))) continue;
                try
                {
                    var json = await active.InvokeAsync($"agent.approval:{hook.Id}", new JsonArray(req.DeepClone()), ApprovalHookTimeout, ct).ConfigureAwait(false);
                    if (JsonNode.Parse(json) is not JsonObject obj) continue;
                    var decision = obj["decision"]?.GetValue<string>()?.Trim().ToLowerInvariant();
                    var reason = obj["reason"]?.GetValue<string>();
                    if (decision == "deny")
                    {
                        return new PluginApprovalVerdict("deny", reason, PluginWorkbench.NameOf(active));
                    }
                    if (decision == "ask" && askVerdict is null)
                    {
                        askVerdict = new PluginApprovalVerdict("ask", reason, PluginWorkbench.NameOf(active));
                    }
                }
                catch (Exception ex) when (ex is PluginInvokeException or TimeoutException or OperationCanceledException or JsonException)
                {
                    active.Write(PluginLogLevel.Warn, $"approvalHook {hook.Id}: {ex.Message}");
                }
            }
        }
        return askVerdict ?? PluginApprovalVerdict.None;
    }

    // ---------------------------------------------------------------- bundled skills (contributes.skills)

    public IReadOnlyList<SkillLibraryEntry> ListBundledSkills()
    {
        var list = new List<SkillLibraryEntry>();
        foreach (var host in ActiveHosts())
        {
            foreach (var skill in host.Manifest.Contributes.Skills)
            {
                var fullPath = Path.GetFullPath(Path.Combine(host.Package.Directory, skill.Path));
                var skillDir = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
                var skillFile = File.Exists(fullPath) ? fullPath : (skillDir is not null ? Path.Combine(skillDir, "SKILL.md") : null);
                if (skillDir is null || skillFile is null || !File.Exists(skillFile)) continue;

                try
                {
                    var body = File.ReadAllText(skillFile);
                    var slug = SkillMarkdownCodec.NormalizeSlug(skill.Name);
                    if (string.IsNullOrEmpty(slug)) slug = SkillMarkdownCodec.NormalizeSlug(skill.Id);
                    list.Add(new SkillLibraryEntry(
                        slug,
                        skill.Localized.Pick(PluginText.Language, "name") ?? skill.Name,
                        skill.Localized.Pick(PluginText.Language, "description") ?? skill.Description ?? "",
                        host.Manifest.Version.ToString(),
                        $"plugin:{host.Id}",
                        SkillInstallScope.UserGlobal,
                        skillDir,
                        body,
                        [],
                        File.GetLastWriteTimeUtc(skillFile),
                        IsThirdParty: !host.Manifest.Builtin));
                }
                catch (IOException)
                {
                    // Ignore unreadable skill file
                }
            }
        }
        return list;
    }

    private IEnumerable<PluginHost> ActiveHosts() =>
        manager.Hosts.Where(h => h.State is not (PluginHostState.Failed or PluginHostState.Stopped));
}
