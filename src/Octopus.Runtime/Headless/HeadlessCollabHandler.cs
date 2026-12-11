using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;

namespace Octopus.Runtime.Headless;

/// <summary>
/// Pure-.NET, zero-UI <see cref="ICollabToolHandler"/> backing <see cref="CollabMcpServer"/> on headless hosts
/// (<c>Octopus.Host</c> and CLI daemon). Supports multi-agent peer discovery, session inspection, messaging,
/// task delegation, cancellation, and thread replies directly over <see cref="HeadlessAcpManager"/>.
/// </summary>
public sealed class HeadlessCollabHandler : ICollabToolHandler
{
    private readonly IProjectService _projects;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly ISettingsStore _settings;
    private readonly Func<IRuntimeSessionHost?> _sessions;
    private readonly ConcurrentDictionary<string, TrackedTask> _tasks = new(StringComparer.Ordinal);

    private sealed record TrackedTask(string TaskId, string ThreadId, string TargetItemId, string CallerItemId);

    public HeadlessCollabHandler(
        IProjectService projects,
        IAgentCatalog catalog,
        IAgentScanner scanner,
        ISettingsStore settings,
        Func<IRuntimeSessionHost?> sessions)
    {
        _projects = projects;
        _catalog = catalog;
        _scanner = scanner;
        _settings = settings;
        _sessions = sessions;
    }

    public JsonArray? ListTools() => BuildToolSchemas();

    public async Task<JsonObject> CallToolAsync(string callerItemId, string toolName, JsonObject? arguments, CancellationToken cancellationToken)
    {
        if (!_settings.Current.Agents.Collab.Enabled)
        {
            return Error("Multi-agent collaboration is disabled in settings.");
        }

        return toolName switch
        {
            "list_peers" => HandleListPeers(callerItemId),
            "read_session" => HandleReadSession(arguments),
            "send_message" => await HandleSendMessageAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "delegate_task" => await HandleDelegateTaskAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "cancel_task" => await HandleCancelTaskAsync(arguments).ConfigureAwait(false),
            "reply_thread" => HandleReplyThread(callerItemId, arguments),
            "orchestrator_capabilities" => HandleCapabilities(),
            _ => Error($"Unknown collaboration tool '{toolName}'."),
        };
    }

    private JsonObject HandleListPeers(string callerItemId)
    {
        var project = _projects.FindProjectOf(callerItemId);
        var sessions = new JsonArray();
        if (project is not null)
        {
            foreach (var item in project.Items)
            {
                if (item.Kind != ProjectItemKind.Agent || item.Id == callerItemId || item.TabClosed) continue;
                var target = _sessions()?.FindConversationTarget(item.Id);
                sessions.Add((JsonNode)new JsonObject
                {
                    ["item_id"] = item.Id,
                    ["agent_id"] = item.AgentId,
                    ["title"] = item.DisplayTitle,
                    ["busy"] = target?.IsBusy ?? false,
                    ["connected"] = target?.IsConnected ?? false,
                });
            }
        }

        var agents = new JsonArray();
        foreach (var def in _catalog.Definitions)
        {
            if (!_settings.Current.Agents.ProfileOf(def.Id).Enabled) continue;
            if (_scanner.Find(def.Id) is null) continue;
            agents.Add((JsonNode)new JsonObject
            {
                ["id"] = def.Id,
                ["name"] = def.Name,
                ["supports_acp"] = def.SupportsAcp,
            });
        }

        return Ok(new JsonObject
        {
            ["sessions"] = sessions,
            ["available_agents"] = agents,
        });
    }

    private JsonObject HandleReadSession(JsonObject? args)
    {
        var itemId = Str(args, "item_id") ?? Str(args, "target_item_id");
        if (string.IsNullOrWhiteSpace(itemId)) return Error("item_id is required.");
        var maxTurns = args?["max_turns"]?.GetValue<int>() ?? 5;
        var target = _sessions()?.FindConversationTarget(itemId);
        if (target is null) return Error($"No live session found for '{itemId}'.");
        return Ok(new JsonObject
        {
            ["item_id"] = itemId,
            ["busy"] = target.IsBusy,
            ["connected"] = target.IsConnected,
            ["summary"] = target.ReadRecentSummary(maxTurns),
        });
    }

    private async Task<JsonObject> HandleSendMessageAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var targetId = Str(args, "item_id") ?? Str(args, "target_item_id");
        var message = Str(args, "message") ?? Str(args, "prompt");
        if (string.IsNullOrWhiteSpace(targetId) || string.IsNullOrWhiteSpace(message))
        {
            return Error("item_id and message are required.");
        }

        var project = _projects.FindProjectOf(targetId);
        var item = _projects.FindItem(targetId);
        if (project is null || item is null) return Error($"Target session '{targetId}' was not found.");

        var bridge = _sessions()?.GetOrCreateCollabBridge(project, item);
        if (bridge is null) return Error($"Target session '{targetId}' cannot receive collaboration messages.");

        var threadId = Str(args, "thread_id") ?? $"thr_{Guid.NewGuid():N}"[..16];
        var envelope = $"[Message from peer session {callerItemId} | thread={threadId}]\n{message}";
        var delivered = await bridge.DeliverCollabPromptAsync(envelope, threadId: threadId, cancellationToken: ct).ConfigureAwait(false);
        return delivered
            ? Ok(new JsonObject { ["delivered"] = true, ["thread_id"] = threadId, ["item_id"] = targetId })
            : Error("Target session rejected the message.");
    }

    private async Task<JsonObject> HandleDelegateTaskAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var prompt = Str(args, "prompt") ?? Str(args, "task");
        if (string.IsNullOrWhiteSpace(prompt)) return Error("prompt is required.");

        var project = _projects.FindProjectOf(callerItemId) ?? _projects.Current;
        if (project is null) return Error("No active project for delegation.");

        var agentId = Str(args, "agent_id") ?? _settings.Current.Agents.DefaultAgentId ?? "claude";
        var def = _catalog.Find(agentId);
        if (def is null || !def.SupportsAcp) return Error($"Agent '{agentId}' is not available for ACP delegation.");

        var title = Str(args, "title") ?? $"[Collab] {def.Name}";
        var taskId = $"task_{Guid.NewGuid():N}"[..16];
        var threadId = Str(args, "thread_id") ?? $"thr_{Guid.NewGuid():N}"[..16];

        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = def.Id,
            Title = title,
            Surface = AgentSurface.Gui,
            ParentItemId = callerItemId,
            Launch = new AgentLaunchOptions
            {
                Model = Str(args, "model"),
                Effort = Str(args, "effort"),
            },
        };
        _projects.AddItem(project, item);

        var bridge = _sessions()?.GetOrCreateCollabBridge(project, item);
        if (bridge is null) return Error($"Could not start agent session for '{def.Id}'.");

        var envelope = $"[Delegated task {taskId} from session {callerItemId} | thread={threadId}]\n{prompt}";
        var accepted = await bridge.DeliverCollabPromptAsync(envelope, threadId: threadId, taskId: taskId, cancellationToken: ct).ConfigureAwait(false);
        if (!accepted) return Error("Delegated agent session did not accept the task.");

        _tasks[taskId] = new TrackedTask(taskId, threadId, item.Id, callerItemId);
        return Ok(new JsonObject
        {
            ["task_id"] = taskId,
            ["thread_id"] = threadId,
            ["item_id"] = item.Id,
            ["agent_id"] = def.Id,
            ["status"] = "queued",
        });
    }

    private async Task<JsonObject> HandleCancelTaskAsync(JsonObject? args)
    {
        var taskId = Str(args, "task_id");
        if (string.IsNullOrWhiteSpace(taskId)) return Error("task_id is required.");
        if (!_tasks.TryRemove(taskId, out var tracked))
        {
            return Error($"Unknown task_id '{taskId}'.");
        }
        var target = _sessions()?.FindCollabBridge(tracked.TargetItemId);
        if (target is not null)
        {
            var turnRef = new CollabTurnRef(tracked.ThreadId, tracked.TaskId);
            target.CancelQueuedCollabPrompts(turnRef);
            await target.CancelActiveTurnAsync(turnRef).ConfigureAwait(false);
        }
        return Ok(new JsonObject { ["task_id"] = taskId, ["cancelled"] = true });
    }

    private static JsonObject HandleReplyThread(string callerItemId, JsonObject? args)
    {
        var threadId = Str(args, "thread_id") ?? "";
        var outcome = CollabResults.NormalizeOutcome(Str(args, "outcome")) ?? CollabResults.Agreed;
        var summary = Str(args, "summary") ?? Str(args, "message") ?? "";
        return Ok(new JsonObject
        {
            ["recorded"] = true,
            ["caller_item_id"] = callerItemId,
            ["thread_id"] = threadId,
            ["outcome"] = outcome,
            ["summary"] = summary,
        });
    }

    private static JsonObject HandleCapabilities() => Ok(new JsonObject
    {
        ["mode"] = "headless",
        ["supports_delegation"] = true,
        ["supports_cancel"] = true,
        ["supports_remote_hosts"] = true,
    });

    private static string? Str(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static JsonObject Ok(JsonObject payload) => new()
    {
        ["content"] = new JsonArray
        {
            (JsonNode)new JsonObject
            {
                ["type"] = "text",
                ["text"] = payload.ToJsonString(),
            },
        },
        ["isError"] = false,
    };

    private static JsonObject Error(string message) => new()
    {
        ["content"] = new JsonArray
        {
            (JsonNode)new JsonObject
            {
                ["type"] = "text",
                ["text"] = message,
            },
        },
        ["isError"] = true,
    };

    private static JsonArray BuildToolSchemas()
    {
        static JsonObject Tool(string name, string desc, JsonObject props, params string[] required)
        {
            var req = new JsonArray();
            for (var i = 0; i < required.Length; i++) req.Add((JsonNode)required[i]);
            return new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = props,
                    ["required"] = req,
                },
            };
        }

        static JsonObject StrProp(string desc) => new() { ["type"] = "string", ["description"] = desc };

        var array = new JsonArray();
        array.Add((JsonNode)Tool("list_peers", "List peer agent sessions in this project and installed agents available for delegation.", new JsonObject()));
        array.Add((JsonNode)Tool("read_session", "Read a concise summary of recent turns from a peer session.",
            new JsonObject { ["item_id"] = StrProp("Peer session item id.") }, "item_id"));
        array.Add((JsonNode)Tool("send_message", "Send a collaboration message to an existing peer session.",
            new JsonObject { ["item_id"] = StrProp("Peer session item id."), ["message"] = StrProp("Message text."), ["thread_id"] = StrProp("Optional thread id.") }, "item_id", "message"));
        array.Add((JsonNode)Tool("delegate_task", "Spawn a new ACP agent session in the project and delegate a task to it.",
            new JsonObject { ["prompt"] = StrProp("Task instructions."), ["agent_id"] = StrProp("Target agent id."), ["title"] = StrProp("Optional session title."), ["model"] = StrProp("Optional model override.") }, "prompt"));
        array.Add((JsonNode)Tool("cancel_task", "Cancel a delegated collaboration task.",
            new JsonObject { ["task_id"] = StrProp("Task id returned by delegate_task.") }, "task_id"));
        array.Add((JsonNode)Tool("reply_thread", "Report a structured collaboration outcome for a thread.",
            new JsonObject { ["thread_id"] = StrProp("Thread id."), ["outcome"] = StrProp("agreed | continue | blocked | needs_input"), ["summary"] = StrProp("Concise result summary.") }, "thread_id"));
        array.Add((JsonNode)Tool("orchestrator_capabilities", "Inspect the collaboration capabilities supported by this Octopus host.", new JsonObject()));
        return array;
    }
}
