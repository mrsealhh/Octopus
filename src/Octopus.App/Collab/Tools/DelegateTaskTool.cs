using System.Text.Json.Nodes;

namespace Octopus.App.Collab.Tools;

/// <summary>MCP tool <c>delegate_task</c> of the collaboration bus: its contract (name, description, schema, arguments).</summary>
public sealed class DelegateTaskTool : ICollabTool
{
    public string Name => "delegate_task";

    public string Description => "Assign a task asynchronously to another agent (e.g. 'codex', 'agy', 'claude') or to an existing session id. Spawning a new agent nests it visually under your session in Octopus and automatically notifies you upon completion. A local receipt includes task_id, session_id, thread_id and the creation delivery_id, including a deduplicated identical task; remote delegation follows the remote-host contract. A reply_thread with default status 'continue' keeps the task Running; 'agreed'/'blocked' finish it and 'needs_input' waits for your answer.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray("target", "goal"),
        ["properties"] = new JsonObject
        {
            ["target"] = new JsonObject { ["type"] = "string", ["description"] = "Agent id/alias to spawn, existing session_id to reuse, or bot:<id> from list_peers.available_bots to open a new chat in an opted-in local Bot." },
            ["goal"] = new JsonObject { ["type"] = "string", ["description"] = "Clear, self-contained task specification and expected output." },
            ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Short title shown under your session in the sidebar and collab ribbon." },
            ["isolation"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("shared", "worktree", "read_only"),
                ["description"] = "Workspace isolation override. Omit to follow the user's global Octopus setting (default: shared). Use 'worktree' for isolated git branch edits or 'read_only' for audits/reviews.",
            },
            ["strict_isolation"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "Opt in to host-enforced isolation. The host refuses with isolation_unavailable when it cannot guarantee confinement; worktree, read_only and shared stay best-effort. Default false.",
            },
            ["surface"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("gui", "terminal"),
                ["description"] = "Optional UI surface override ('gui' ACP or 'terminal' CLI). Defaults to Octopus settings.",
            },
            ["model"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional model id override for the target agent. Omit unless the user explicitly requested a specific model; omitting uses the target agent's configured default model in Octopus. Never copy your own model or guess.",
            },
            ["effort"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional reasoning effort override. Omit unless the user explicitly requested a specific reasoning effort; omitting uses the target agent's configured default.",
            },
            ["device"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional device_id from list_peers.devices: runs the agent on that other computer, in a new git worktree "
                    + "of your project there made from your current HEAD (always worktree isolation; nothing is merged back automatically).",
            },
            ["project_id"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional project id: a remote project from list_peers.remote_projects starts the agent on that other computer "
                    + "(isolation 'shared' only); a local project from list_peers.projects (only offered when the target is a Bot) runs the "
                    + "delegated chat in that folder on this computer. Omit to use your own project, or the target Bot's own directory.",
            },
            ["account"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional account id configured for the target agent (Settings → Agents → Accounts). "
                    + "Only a newly spawned session can select one; an existing session keeps the account it started with. Omit to use the user's default.",
            },
            ["context_files"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Optional list of relevant workspace file paths to highlight for the delegate.",
            },
            ["remote_guarantees"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("reply_correlation", "stop_reasons") },
                ["description"] = "Optional guarantees a delegate on another computer must have. Checked against that host before any work starts; omitted means best effort, which older hosts still serve. 'reply_correlation': the mirror follows this delivery through the host's structured turn attribution instead of the prompt text. 'stop_reasons': the host sends a typed stop kind so a manual stop, an ordinary end and a lost agent stay distinct.",
            },
            ["source_snapshot_id"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional in-run opaque id returned by prepare_source_snapshot. Only valid for a newly spawned local agent with isolation 'worktree' or 'read_only'; the host materializes and verifies the pinned HEAD, tracked working state, and untracked payload in that independent worktree before any prompt. Preparation, non-git state, mismatch, or drift refuses the delegation instead of falling back.",
            },
            ["expect_independent_judge"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "Optional strict vendor-independence requirement for a newly spawned local GUI read_only delegate with source_snapshot_id. The host refuses same-vendor or unverified caller or judge backends before dispatch, then rechecks the judge's actual backend before the first prompt.",
            },
            ["dedup_key"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional caller-controlled retry correlation key. Exact pinned retries with the same request and key may reuse their in-flight receipt; omitting it intentionally creates a fresh parallel seat.",
            },
            ["batch_id"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional: join an open batch you own (from batch_open). Its wake policy then decides when you hear about reports.",
            },
            ["stage"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional stage label stored on batch membership (for example 'build' or 'review'); milestone batches can match it.",
            },
            ["permission"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("default", "acceptEdits", "plan", "auto", "dontAsk", "full"),
                ["description"] = "Optional permission mode override for the delegated agent. Cross-device delegations default to 'full' (except isolation 'read_only' which uses 'plan').",
            },
            ["auto_fetch"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "For device delegations: automatically fetch the remote worktree into a local octopus/device/... branch when the task finishes cleanly (never merges automatically). Defaults to true.",
            },
        },
    };

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct)
    {
        if (!args.TryStringList("remote_guarantees", out var guarantees, out var guaranteeError))
        {
            return Task.FromResult(CollabToolResult.Error($"'remote_guarantees' {guaranteeError}."));
        }
        var batchId = args.PresentString("batch_id", out _, out var batchIdMalformed);
        if (batchIdMalformed && !args.IsNull("batch_id"))
        {
            return Task.FromResult(CollabToolResult.Error("'batch_id' must be a string when present."));
        }
        var strictIsolation = args.Bool("strict_isolation");
        if (args.Has("strict_isolation") && strictIsolation is null)
        {
            return Task.FromResult(CollabToolResult.Error("'strict_isolation' must be a boolean (true or false)."));
        }

        if (!args.TryNonBlankStringIfPresent("account", out var account, out var accountError))
        {
            return Task.FromResult(CollabToolResult.Error(accountError!));
        }
        if (!BatchToolArgs.TryOptionalString(args, "stage", out var stage, out var stageError))
        {
            return Task.FromResult(CollabToolResult.Error(stageError!));
        }
        var autoFetch = args.Bool("auto_fetch");
        if (args.Has("auto_fetch") && autoFetch is null)
        {
            return Task.FromResult(CollabToolResult.Error("'auto_fetch' must be a boolean (true or false)."));
        }
        var sourceSnapshotId = args.PresentString("source_snapshot_id", out var sourceSnapshotPresent, out var sourceSnapshotMalformed);
        if (sourceSnapshotMalformed)
        {
            return Task.FromResult(CollabToolResult.Error("'source_snapshot_id' must be a non-empty string when present; omit the property to use ordinary shared state."));
        }
        if (sourceSnapshotPresent && string.IsNullOrWhiteSpace(sourceSnapshotId))
        {
            return Task.FromResult(CollabToolResult.Error("'source_snapshot_id' must be a non-empty string when present; omit the property to use ordinary shared state."));
        }
        var expectIndependentJudge = args.Bool("expect_independent_judge");
        if (args.Has("expect_independent_judge") && expectIndependentJudge is null)
        {
            return Task.FromResult(CollabToolResult.Error("'expect_independent_judge' must be a boolean (true or false)."));
        }
        var dedupKey = args.PresentString("dedup_key", out _, out var dedupMalformed);
        if (dedupMalformed || (args.HasKey("dedup_key") && string.IsNullOrWhiteSpace(dedupKey)))
        {
            return Task.FromResult(CollabToolResult.Error("'dedup_key' must be a non-empty string when present."));
        }
        return ops.DelegateTaskAsync(callerItemId, new CollabDelegateRequest(args.Str("target") ?? "", args.Str("goal") ?? "")
        {
            Title = args.Str("title"),
            Isolation = args.Str("isolation"),
            StrictIsolation = strictIsolation ?? false,
            Surface = args.Str("surface"),
            Model = CollabCoordinator.NormalizeDelegationSelector(args.Str("model")),
            Effort = CollabCoordinator.NormalizeDelegationSelector(args.Str("effort")),
            ContextFiles = args.StringList("context_files"),
            ProjectId = args.Str("project_id"),
            Device = args.Str("device"),
            RemoteGuarantees = guarantees,
            Account = account,
            BatchId = batchId,
            Stage = stage,
            Permission = args.Str("permission"),
            AutoFetch = autoFetch,
            SourceSnapshotId = sourceSnapshotId?.Trim(),
            SourceSnapshotSpecified = sourceSnapshotPresent,
            DedupKey = dedupKey?.Trim(),
            ExpectIndependentJudge = expectIndependentJudge ?? false,
        }, ct);
    }
}
