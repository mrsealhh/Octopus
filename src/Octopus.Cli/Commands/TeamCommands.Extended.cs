using System.Text.Json.Serialization;
using Octopus.Remote.Relay;

namespace Octopus.Cli.Commands;

internal static partial class TeamCommands
{
    private static async Task<int> RunHostsAsync(
        CliOutput output,
        Func<bool, CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        string[] args,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        if (args.Length < 1 || args[0] is "-h" or "--help")
        {
            output.Info("Usage: octopus team hosts <team-id>");
            return args.Length < 1 ? CliExitCodes.Usage : CliExitCodes.Success;
        }

        var teamId = args[0];
        var (ok, hosts) = await ExecuteWithAuthRetryAsync(
            output,
            getEndpoint,
            ep => RelayTeamClient.ListSelfHostedHostsAsync(ep, teamId, ct, httpClient),
            ct).ConfigureAwait(false);
        if (!ok) return CliExitCodes.Error;

        if (output.IsJson)
        {
            output.WriteJson(hosts!.ToArray(), TeamCliExtJson.Default.TeamSelfHostedHostInfoArray);
            return CliExitCodes.Success;
        }

        if (hosts!.Count == 0)
        {
            output.Info("No self-hosted hosts enrolled in this team.");
            return CliExitCodes.Success;
        }

        foreach (var h in hosts)
        {
            var status = h.Online ? "online" : h.Status;
            output.Info($"{h.Id,-18} {h.Name,-24} {status,-10} {h.EffectiveAccessLevel,-12} {h.Os ?? "-"}/{h.Arch ?? "-"}");
        }
        return CliExitCodes.Success;
    }

    private static async Task<int> RunRolesAsync(
        CliOutput output,
        Func<bool, CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        string[] args,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        if (args.Length < 1 || args[0] is "-h" or "--help")
        {
            output.Info("Usage: octopus team roles <team-id>");
            return args.Length < 1 ? CliExitCodes.Usage : CliExitCodes.Success;
        }

        var (ok, roles) = await ExecuteWithAuthRetryAsync(
            output,
            getEndpoint,
            ep => RelayTeamClient.ListRolesAsync(ep, args[0], ct, httpClient),
            ct).ConfigureAwait(false);
        if (!ok) return CliExitCodes.Error;

        if (output.IsJson)
        {
            output.WriteJson(roles!.ToArray(), TeamCliExtJson.Default.TeamRoleInfoArray);
            return CliExitCodes.Success;
        }

        foreach (var r in roles!)
        {
            var kind = r.IsBuiltIn ? "built-in" : "custom";
            output.Info($"{r.Id,-20} {r.Name,-18} {kind,-10} perms={r.Permissions.Count}");
        }
        return CliExitCodes.Success;
    }

    private static async Task<int> RunGroupsAsync(
        CliOutput output,
        Func<bool, CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        string[] args,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        if (args.Length < 1 || args[0] is "-h" or "--help")
        {
            output.Info("Usage: octopus team groups <team-id>");
            return args.Length < 1 ? CliExitCodes.Usage : CliExitCodes.Success;
        }

        var (ok, groups) = await ExecuteWithAuthRetryAsync(
            output,
            getEndpoint,
            ep => RelayTeamClient.ListGroupsAsync(ep, args[0], ct, httpClient),
            ct).ConfigureAwait(false);
        if (!ok) return CliExitCodes.Error;

        if (output.IsJson)
        {
            output.WriteJson(groups!.ToArray(), TeamCliExtJson.Default.TeamGroupInfoArray);
            return CliExitCodes.Success;
        }

        if (groups!.Count == 0)
        {
            output.Info("No groups defined in this team.");
            return CliExitCodes.Success;
        }

        foreach (var g in groups)
        {
            output.Info($"{g.Id,-18} {g.Name,-24} members={g.MemberAccountIds.Count}");
        }
        return CliExitCodes.Success;
    }

    private static async Task<int> RunPresenceAsync(
        CliOutput output,
        Func<bool, CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        string[] args,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        if (args.Length < 1 || args[0] is "-h" or "--help")
        {
            output.Info("Usage: octopus team presence <team-id>");
            return args.Length < 1 ? CliExitCodes.Usage : CliExitCodes.Success;
        }

        var (ok, members) = await ExecuteWithAuthRetryAsync(
            output,
            getEndpoint,
            ep => RelayTeamClient.ListPresenceAsync(ep, args[0], ct, httpClient),
            ct).ConfigureAwait(false);
        if (!ok) return CliExitCodes.Error;

        if (output.IsJson)
        {
            output.WriteJson(members!.ToArray(), TeamCliExtJson.Default.TeamPresenceInfoArray);
            return CliExitCodes.Success;
        }

        if (members!.Count == 0)
        {
            output.Info("No team members currently online.");
            return CliExitCodes.Success;
        }

        foreach (var m in members)
        {
            output.Info($"{m.DisplayName,-20} {m.Status,-8} host={m.ActiveHostName ?? "-"} agent={m.ActiveAgentId ?? "-"}");
        }
        return CliExitCodes.Success;
    }

    private static async Task<int> RunSessionsAsync(
        CliOutput output,
        Func<bool, CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        string[] args,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        if (args.Length < 1 || args[0] is "-h" or "--help")
        {
            output.Info("Usage: octopus team sessions <team-id>");
            return args.Length < 1 ? CliExitCodes.Usage : CliExitCodes.Success;
        }

        var (ok, sessions) = await ExecuteWithAuthRetryAsync(
            output,
            getEndpoint,
            ep => RelayTeamClient.ListSharedSessionsAsync(ep, args[0], null, ct, httpClient),
            ct).ConfigureAwait(false);
        if (!ok) return CliExitCodes.Error;

        if (output.IsJson)
        {
            output.WriteJson(sessions!.ToArray(), TeamCliExtJson.Default.TeamSharedSessionInfoArray);
            return CliExitCodes.Success;
        }

        if (sessions!.Count == 0)
        {
            output.Info("No shared sessions found.");
            return CliExitCodes.Success;
        }

        foreach (var s in sessions)
        {
            output.Info($"{s.Id,-18} {s.Status,-16} {s.Visibility,-18} driver={s.ActiveDriverAccountId}  {s.Title}");
        }
        return CliExitCodes.Success;
    }

    private static async Task<int> RunApprovalsAsync(
        CliOutput output,
        Func<bool, CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        string[] args,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        if (args.Length < 1 || args[0] is "-h" or "--help")
        {
            output.Info("Usage: octopus team approvals <team-id> [--approve <approval-id> | --deny <approval-id>] [--note <text>]");
            return args.Length < 1 ? CliExitCodes.Usage : CliExitCodes.Success;
        }

        var teamId = args[0];
        string? approveId = null;
        string? denyId = null;
        string? note = null;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--approve" && i + 1 < args.Length) approveId = args[++i];
            else if (args[i] == "--deny" && i + 1 < args.Length) denyId = args[++i];
            else if (args[i] == "--note" && i + 1 < args.Length) note = args[++i];
        }

        if (!string.IsNullOrWhiteSpace(approveId) || !string.IsNullOrWhiteSpace(denyId))
        {
            var isApprove = !string.IsNullOrWhiteSpace(approveId);
            var targetId = isApprove ? approveId! : denyId!;
            var (ok, resolved) = await ExecuteWithAuthRetryAsync(
                output,
                getEndpoint,
                ep => RelayTeamClient.ResolveApprovalAsync(ep, teamId, targetId, isApprove, note, ct, httpClient),
                ct).ConfigureAwait(false);
            if (!ok) return CliExitCodes.Error;

            if (output.IsJson)
            {
                output.WriteJson(resolved!, TeamCliExtJson.Default.TeamSessionApprovalInfo);
                return CliExitCodes.Success;
            }

            output.Info($"Approval {resolved!.Id} -> {resolved.Status}");
            return CliExitCodes.Success;
        }

        var (listOk, approvals) = await ExecuteWithAuthRetryAsync(
            output,
            getEndpoint,
            ep => RelayTeamClient.ListApprovalsAsync(ep, teamId, "pending", ct, httpClient),
            ct).ConfigureAwait(false);
        if (!listOk) return CliExitCodes.Error;

        if (output.IsJson)
        {
            output.WriteJson(approvals!.ToArray(), TeamCliExtJson.Default.TeamSessionApprovalInfoArray);
            return CliExitCodes.Success;
        }

        if (approvals!.Count == 0)
        {
            output.Info("No pending approvals.");
            return CliExitCodes.Success;
        }

        foreach (var a in approvals)
        {
            output.Info($"{a.Id,-18} [{a.RiskLevel,-8}] {a.ToolName,-14} by={a.RequestedByAccountId}  {a.Summary}");
        }
        return CliExitCodes.Success;
    }

    private static async Task<int> RunActivityAsync(
        CliOutput output,
        Func<bool, CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        string[] args,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        if (args.Length < 1 || args[0] is "-h" or "--help")
        {
            output.Info("Usage: octopus team activity <team-id> [--severity info|medium|high|critical] [--query <text>] [--limit 50]");
            return args.Length < 1 ? CliExitCodes.Usage : CliExitCodes.Success;
        }

        var teamId = args[0];
        string? severity = null;
        string? query = null;
        var limit = 50;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--severity" && i + 1 < args.Length) severity = args[++i];
            else if (args[i] == "--query" && i + 1 < args.Length) query = args[++i];
            else if (args[i] == "--limit" && i + 1 < args.Length && TryParsePositiveRange(args[++i], 1, 500, out var parsed)) limit = parsed;
        }

        var (ok, items) = await ExecuteWithAuthRetryAsync(
            output,
            getEndpoint,
            ep => RelayTeamClient.ListUnifiedActivityAsync(ep, teamId, severity, query, limit, ct, httpClient),
            ct).ConfigureAwait(false);
        if (!ok) return CliExitCodes.Error;

        if (output.IsJson)
        {
            output.WriteJson(items!.ToArray(), TeamCliExtJson.Default.TeamUnifiedActivityInfoArray);
            return CliExitCodes.Success;
        }

        if (items!.Count == 0)
        {
            output.Info("No activity events matched.");
            return CliExitCodes.Success;
        }

        foreach (var item in items)
        {
            output.Info($"{FormatUtcTime(item.OccurredAt)} [{item.Source,-9}/{item.Severity,-8}] {item.EventType,-22} {item.Summary}");
        }
        return CliExitCodes.Success;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TeamSelfHostedHostInfo[]))]
[JsonSerializable(typeof(TeamRoleInfo[]))]
[JsonSerializable(typeof(TeamGroupInfo[]))]
[JsonSerializable(typeof(TeamPresenceInfo[]))]
[JsonSerializable(typeof(TeamSharedSessionInfo[]))]
[JsonSerializable(typeof(TeamSessionApprovalInfo))]
[JsonSerializable(typeof(TeamSessionApprovalInfo[]))]
[JsonSerializable(typeof(TeamUnifiedActivityInfo[]))]
internal sealed partial class TeamCliExtJson : JsonSerializerContext;
