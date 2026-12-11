using System.Text.Json.Nodes;

namespace Octopus.App.Collab.Tools;

/// <summary>MCP tool <c>list_peers</c> of the collaboration bus: its contract (name, description, schema, arguments).</summary>
public sealed class ListPeersTool : ICollabTool
{
    public string Name => "list_peers";

    public string Description => "List active agent/terminal sessions in the current Octopus project (or merged project group), sessions in projects on other paired computers (with their host), remote projects you can delegate into, plus installed coding agents (e.g. codex, agy, claude) available for delegation.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["scope"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("project", "group"),
                ["description"] = "Defaults to 'group' (current project plus merged-workspace group peers).",
            },
        },
    };

    public async Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct)
    {
        var scope = args.Str("scope") ?? "group";
        var peersArr = new JsonArray();
        foreach (var p in ops.ListPeers(callerItemId, scope))
        {
            var peer = new JsonObject
            {
                ["session_id"] = p.ItemId,
                ["is_self"] = p.ItemId == callerItemId,
                ["agent_id"] = p.AgentId,
                ["agent_name"] = p.AgentName,
                ["title"] = p.Title,
                ["surface"] = p.Surface,
                ["status"] = p.Status,
                ["working_directory"] = p.WorkingDirectory,
                ["branch"] = p.Branch,
                ["parent_session_id"] = p.ParentItemId,
                ["isolation"] = p.Isolation,
                ["summary"] = p.Summary,
            };
            if (p.Host is not null) peer["host"] = p.Host;
            peer["model_vendor"] = p.ModelVendor;
            peer["model_vendor_source"] = p.ModelVendorSource;
            peer["backend_ref_kind"] = p.BackendRefKind;
            peersArr.Add((JsonNode)peer);
        }

        var agentsArr = new JsonArray();
        foreach (var a in ops.ListAvailableAgents(callerItemId))
        {
            var aliasArr = new JsonArray();
            foreach (var al in a.Aliases) aliasArr.Add((JsonNode)JsonValue.Create(al));
            var agentObj = new JsonObject
            {
                ["agent_id"] = a.AgentId,
                ["name"] = a.Name,
                ["supports_acp"] = a.SupportsAcp,
                ["default_surface"] = a.DefaultSurface,
                ["aliases"] = aliasArr,
                ["model_vendor"] = a.ModelVendor,
                ["model_vendor_source"] = a.ModelVendorSource,
                ["backend_ref_kind"] = a.BackendRefKind,
            };
            if (!string.IsNullOrWhiteSpace(a.DefaultModel))
            {
                agentObj["default_model"] = a.DefaultModel;
            }
            agentsArr.Add((JsonNode)agentObj);
        }

        var payload = new JsonObject
        {
            ["caller_session_id"] = callerItemId,
            ["default_isolation"] = CollabCoordinator.IsolationToKey(ops.DefaultIsolation),
            ["active_sessions"] = peersArr,
            ["available_agents"] = agentsArr,
        };
        var remoteProjects = ops.CanUseProjectTools(callerItemId) ? ops.ListRemoteProjects() : [];
        if (remoteProjects.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var project in remoteProjects)
            {
                arr.Add((JsonNode)new JsonObject
                {
                    ["project_id"] = project.ProjectId,
                    ["name"] = project.Name,
                    ["host"] = project.Host,
                    ["path"] = project.Path,
                });
            }
            payload["remote_projects"] = arr;
            payload["remote_hint"] = "Pass a remote project_id to delegate_task to start an agent on that computer; send_message/read_session/cancel_task work on remote sessions too.";
        }
        var devices = ops.CanUseProjectTools(callerItemId) ? ops.ListDevices() : [];
        if (devices.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var device in devices)
            {
                var agents = new JsonArray();
                foreach (var agent in device.Agents)
                {
                    agents.Add((JsonNode)new JsonObject { ["agent_id"] = agent.AgentId, ["name"] = agent.Name, ["is_default"] = agent.IsDefault });
                }
                arr.Add((JsonNode)new JsonObject
                {
                    ["device_id"] = device.DeviceId,
                    ["name"] = device.Name,
                    ["online"] = device.Online,
                    ["agents"] = agents,
                });
            }
            payload["devices"] = arr;
            payload["device_hint"] = "Pass device=<device_id> and target=<agent_id> to delegate_task to run that computer's agent in a new git worktree of your project there.";
        }
        var localProjects = ops.ListLocalProjects(callerItemId);
        if (localProjects.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var project in localProjects)
            {
                arr.Add((JsonNode)new JsonObject
                {
                    ["project_id"] = project.ProjectId,
                    ["name"] = project.Name,
                    ["path"] = project.Path,
                });
            }
            payload["projects"] = arr;
            payload["project_hint"] = "Pass a project_id from projects to delegate_task to run the delegated chat in that folder (a git worktree of it is used when isolation allows); without one the target Bot's own directory is used.";
        }
        var bots = await ops.ListDelegatableBotsAsync(callerItemId, ct).ConfigureAwait(false);
        if (bots.Count > 0)
        {
            var array = new JsonArray();
            foreach (var bot in bots)
                array.Add((JsonNode)new JsonObject { ["target"] = $"bot:{bot.Id}", ["name"] = bot.Name });
            payload["available_bots"] = array;
            payload["bot_hint"] = "Use an exact target from available_bots to open a new chat in that Bot. Pass isolation=shared explicitly if the global default is different; the target uses its own Bot settings. Use the returned session and thread for follow-up.";
        }
        return CollabToolResult.Ok(payload);
    }
}
