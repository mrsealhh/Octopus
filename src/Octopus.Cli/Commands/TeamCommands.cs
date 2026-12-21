using System.Globalization;
using Octopus.Remote.Relay;

namespace Octopus.Cli.Commands;

internal static partial class TeamCommands
{
    internal const int DefaultUsageDays = 7;
    internal const int DefaultAuditLimit = 20;

    public static async Task<int> RunTeamAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        return await RunTeamCoreAsync(
            ctx.Output,
            async (fresh, token) =>
            {
                await ctx.Relay.LoadAsync().ConfigureAwait(false);
                return await ctx.Relay.GetAsync(fresh: fresh, cancellationToken: token).ConfigureAwait(false);
            },
            args,
            httpClient: null,
            ct).ConfigureAwait(false);
    }

    internal static Task<int> RunTeamCoreAsync(
        CliOutput output,
        Func<CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        string[] args,
        HttpClient? httpClient,
        CancellationToken ct) =>
        RunTeamCoreAsync(output, (_, token) => getEndpoint(token), args, httpClient, ct);

    internal static async Task<int> RunTeamCoreAsync(
        CliOutput output,
        Func<bool, CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        string[] args,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage(output);
            return CliExitCodes.Success;
        }

        var sub = args[0].ToLowerInvariant();
        var subArgs = args[1..];

        return sub switch
        {
            "list" or "ls" => await RunListAsync(output, getEndpoint, subArgs, httpClient, ct).ConfigureAwait(false),
            "machines" => await RunMachinesAsync(output, getEndpoint, subArgs, httpClient, ct).ConfigureAwait(false),
            "hosts" => await RunHostsAsync(output, getEndpoint, subArgs, httpClient, ct).ConfigureAwait(false),
            "roles" => await RunRolesAsync(output, getEndpoint, subArgs, httpClient, ct).ConfigureAwait(false),
            "groups" => await RunGroupsAsync(output, getEndpoint, subArgs, httpClient, ct).ConfigureAwait(false),
            "presence" => await RunPresenceAsync(output, getEndpoint, subArgs, httpClient, ct).ConfigureAwait(false),
            "sessions" => await RunSessionsAsync(output, getEndpoint, subArgs, httpClient, ct).ConfigureAwait(false),
            "approvals" => await RunApprovalsAsync(output, getEndpoint, subArgs, httpClient, ct).ConfigureAwait(false),
            "activity" => await RunActivityAsync(output, getEndpoint, subArgs, httpClient, ct).ConfigureAwait(false),
            "usage" => await RunUsageAsync(output, getEndpoint, subArgs, httpClient, ct).ConfigureAwait(false),
            "audit" => await RunAuditAsync(output, getEndpoint, subArgs, httpClient, ct).ConfigureAwait(false),
            _ => UnknownSubcommand(output, sub),
        };
    }

    private static async Task<int> RunListAsync(
        CliOutput output,
        Func<bool, CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        string[] args,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        if (args.Any(static a => a is "-h" or "--help"))
        {
            output.Info("Usage: octopus team list");
            return CliExitCodes.Success;
        }

        if (args.Length > 0)
        {
            output.Error($"Unexpected argument '{args[0]}'. Usage: octopus team list");
            return CliExitCodes.Usage;
        }

        try
        {
            var (ok, teams) = await ExecuteWithAuthRetryAsync(
                output,
                getEndpoint,
                endpoint => RelayTeamClient.ListTeamsAsync(endpoint, ct, httpClient),
                ct).ConfigureAwait(false);
            if (!ok) return CliExitCodes.Error;
            var items = teams!
                .Select(static t => new TeamSummaryOutput(t.Id, t.Name, t.Slug, t.Role, t.Plan, t.MemberCount, t.CreatedAt))
                .ToArray();

            if (output.IsJson)
            {
                output.WriteJson(items, CliJsonContext.Default.TeamSummaryOutputArray);
            }
            else if (items.Length == 0)
            {
                output.Info("You do not belong to any teams.");
            }
            else
            {
                output.WriteTable(
                    ["TEAM ID", "NAME", "SLUG", "ROLE", "MEMBERS"],
                    [.. items.Select(static t => new[]
                    {
                        t.Id,
                        t.Name,
                        t.Slug ?? "-",
                        t.Role,
                        t.MemberCount?.ToString(CultureInfo.InvariantCulture) ?? "-",
                    })]);
            }

            return CliExitCodes.Success;
        }
        catch (RelayException ex)
        {
            output.Error(ex.Message);
            return CliExitCodes.Error;
        }
    }

    private static async Task<int> RunMachinesAsync(
        CliOutput output,
        Func<bool, CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        string[] args,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        if (args.Any(static a => a is "-h" or "--help"))
        {
            output.Info("Usage: octopus team machines <team-id>");
            return CliExitCodes.Success;
        }

        if (args.Length != 1 || string.IsNullOrWhiteSpace(args[0]) || args[0].StartsWith('-'))
        {
            output.Error("Usage: octopus team machines <team-id>");
            return CliExitCodes.Usage;
        }

        var teamId = args[0].Trim();

        try
        {
            var (ok, machines) = await ExecuteWithAuthRetryAsync(
                output,
                getEndpoint,
                endpoint => RelayTeamClient.ListCloudMachinesAsync(endpoint, teamId, ct, httpClient),
                ct).ConfigureAwait(false);
            if (!ok) return CliExitCodes.Error;
            var items = machines!
                .Select(static m => new TeamMachineOutput(
                    m.Id, m.Name, m.Region, m.State, m.Online, m.AccessLevel, m.DeviceId, m.PlanId, m.ImageVersion))
                .ToArray();

            if (output.IsJson)
            {
                output.WriteJson(items, CliJsonContext.Default.TeamMachineOutputArray);
            }
            else if (items.Length == 0)
            {
                output.Info($"No shared cloud machines found for team '{teamId}'.");
            }
            else
            {
                output.WriteTable(
                    ["NAME", "ID", "REGION", "STATE", "ONLINE", "ACCESS LEVEL"],
                    [.. items.Select(static m => new[]
                    {
                        m.Name,
                        m.Id,
                        m.Region ?? "-",
                        m.State,
                        m.Online ? "yes" : "no",
                        m.AccessLevel,
                    })]);
            }

            return CliExitCodes.Success;
        }
        catch (RelayException ex)
        {
            output.Error(ex.Message);
            return CliExitCodes.Error;
        }
    }

    private static async Task<int> RunUsageAsync(
        CliOutput output,
        Func<bool, CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        string[] args,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        if (args.Any(static a => a is "-h" or "--help"))
        {
            output.Info("Usage: octopus team usage <team-id> [--days 7]");
            return CliExitCodes.Success;
        }

        string? teamId = null;
        var days = DefaultUsageDays;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--days")
            {
                if (i + 1 >= args.Length || !TryParsePositiveRange(args[++i], 1, 365, out days))
                {
                    output.Error("--days requires an integer between 1 and 365.");
                    return CliExitCodes.Usage;
                }
                continue;
            }

            if (arg.StartsWith("--days=", StringComparison.Ordinal))
            {
                if (!TryParsePositiveRange(arg["--days=".Length..], 1, 365, out days))
                {
                    output.Error("--days requires an integer between 1 and 365.");
                    return CliExitCodes.Usage;
                }
                continue;
            }

            if (arg.StartsWith('-'))
            {
                output.Error($"Unknown option '{arg}'. Usage: octopus team usage <team-id> [--days 7]");
                return CliExitCodes.Usage;
            }

            if (teamId is null)
            {
                teamId = arg.Trim();
            }
            else
            {
                output.Error($"Unexpected argument '{arg}'. Usage: octopus team usage <team-id> [--days 7]");
                return CliExitCodes.Usage;
            }
        }

        if (string.IsNullOrWhiteSpace(teamId))
        {
            output.Error("Usage: octopus team usage <team-id> [--days 7]");
            return CliExitCodes.Usage;
        }

        try
        {
            var (ok, usage) = await ExecuteWithAuthRetryAsync(
                output,
                getEndpoint,
                endpoint => RelayTeamClient.GetUsageAsync(endpoint, teamId, days, ct, httpClient),
                ct).ConfigureAwait(false);
            if (!ok) return CliExitCodes.Error;
            var rollups = usage!.DailyRollups
                .Select(static r => new TeamUsageRollupOutput(
                    r.Day, r.AccountId, r.DisplayName, r.Model,
                    r.RequestCount, r.InputTokens, r.OutputTokens, r.CachedTokens, r.TotalTokens, r.CostUsd))
                .ToArray();
            var requests = usage.RecentRequests
                .Select(static r => new TeamUsageRequestOutput(
                    r.Id, r.AccountId, r.DisplayName, r.Model, r.AgentId, r.MachineId,
                    r.InputTokens, r.OutputTokens, r.CostUsd, r.Status, r.CreatedAt))
                .ToArray();

            var totalRequests = rollups.Length > 0 ? rollups.Sum(static r => r.RequestCount) : requests.Length;
            var totalInput = rollups.Length > 0 ? rollups.Sum(static r => r.InputTokens) : requests.Sum(static r => r.InputTokens);
            var totalOutput = rollups.Length > 0 ? rollups.Sum(static r => r.OutputTokens) : requests.Sum(static r => r.OutputTokens);
            var totalTokens = rollups.Length > 0 ? rollups.Sum(static r => r.TotalTokens) : requests.Sum(static r => r.InputTokens + r.OutputTokens);
            var totalCost = rollups.Length > 0 ? rollups.Sum(static r => r.CostUsd) : requests.Sum(static r => r.CostUsd);

            var payload = new TeamUsageOutput(
                teamId,
                usage.FromDay,
                usage.ToDay,
                totalRequests,
                totalInput,
                totalOutput,
                totalCost,
                rollups,
                requests);

            if (output.IsJson)
            {
                output.WriteJson(payload, CliJsonContext.Default.TeamUsageOutput);
                return CliExitCodes.Success;
            }

            var range = !string.IsNullOrWhiteSpace(usage.FromDay) || !string.IsNullOrWhiteSpace(usage.ToDay)
                ? $" ({usage.FromDay} .. {usage.ToDay})"
                : $" (last {days}d)";
            output.Info(string.Format(
                CultureInfo.InvariantCulture,
                "Team usage {0}{1}: {2} requests, {3} tokens ({4} in / {5} out), ${6:F4}",
                teamId,
                range,
                totalRequests,
                totalTokens,
                totalInput,
                totalOutput,
                totalCost));

            if (rollups.Length > 0)
            {
                output.WriteTable(
                    ["DAY", "MEMBER", "MODEL", "REQUESTS", "TOKENS", "COST (USD)"],
                    [.. rollups.Select(static r => new[]
                    {
                        string.IsNullOrWhiteSpace(r.Day) ? "-" : r.Day,
                        r.DisplayName ?? r.AccountId ?? "team",
                        r.Model ?? "-",
                        r.RequestCount.ToString(CultureInfo.InvariantCulture),
                        r.TotalTokens.ToString(CultureInfo.InvariantCulture),
                        string.Format(CultureInfo.InvariantCulture, "${0:F4}", r.CostUsd),
                    })]);
            }
            else if (requests.Length > 0)
            {
                output.WriteTable(
                    ["TIME", "MEMBER", "MODEL", "TOKENS", "COST (USD)", "STATUS"],
                    [.. requests.Select(static r => new[]
                    {
                        FormatUtcTime(r.CreatedAt),
                        r.DisplayName ?? r.AccountId ?? "-",
                        r.Model ?? "-",
                        (r.InputTokens + r.OutputTokens).ToString(CultureInfo.InvariantCulture),
                        string.Format(CultureInfo.InvariantCulture, "${0:F4}", r.CostUsd),
                        r.Status ?? "-",
                    })]);
            }
            else
            {
                output.Info("No usage recorded for this period.");
            }

            return CliExitCodes.Success;
        }
        catch (RelayException ex)
        {
            output.Error(ex.Message);
            return CliExitCodes.Error;
        }
    }

    private static async Task<int> RunAuditAsync(
        CliOutput output,
        Func<bool, CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        string[] args,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        if (args.Any(static a => a is "-h" or "--help"))
        {
            output.Info("Usage: octopus team audit <team-id> [--limit 20]");
            return CliExitCodes.Success;
        }

        string? teamId = null;
        var limit = DefaultAuditLimit;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--limit")
            {
                if (i + 1 >= args.Length || !TryParsePositiveRange(args[++i], 1, 500, out limit))
                {
                    output.Error("--limit requires an integer between 1 and 500.");
                    return CliExitCodes.Usage;
                }
                continue;
            }

            if (arg.StartsWith("--limit=", StringComparison.Ordinal))
            {
                if (!TryParsePositiveRange(arg["--limit=".Length..], 1, 500, out limit))
                {
                    output.Error("--limit requires an integer between 1 and 500.");
                    return CliExitCodes.Usage;
                }
                continue;
            }

            if (arg.StartsWith('-'))
            {
                output.Error($"Unknown option '{arg}'. Usage: octopus team audit <team-id> [--limit 20]");
                return CliExitCodes.Usage;
            }

            if (teamId is null)
            {
                teamId = arg.Trim();
            }
            else
            {
                output.Error($"Unexpected argument '{arg}'. Usage: octopus team audit <team-id> [--limit 20]");
                return CliExitCodes.Usage;
            }
        }

        if (string.IsNullOrWhiteSpace(teamId))
        {
            output.Error("Usage: octopus team audit <team-id> [--limit 20]");
            return CliExitCodes.Usage;
        }

        try
        {
            var (ok, events) = await ExecuteWithAuthRetryAsync(
                output,
                getEndpoint,
                endpoint => RelayTeamClient.GetAuditEventsAsync(endpoint, teamId, limit, ct, httpClient),
                ct).ConfigureAwait(false);
            if (!ok) return CliExitCodes.Error;
            var items = events!
                .Select(static e => new TeamAuditEventOutput(
                    e.Id, e.Action, e.ActorAccountId, e.ActorName, e.TargetType, e.TargetId, e.Summary, e.CreatedAt))
                .ToArray();

            if (output.IsJson)
            {
                output.WriteJson(items, CliJsonContext.Default.TeamAuditEventOutputArray);
            }
            else if (items.Length == 0)
            {
                output.Info($"No audit events found for team '{teamId}'.");
            }
            else
            {
                output.WriteTable(
                    ["TIME", "ACTION", "ACTOR", "TARGET", "SUMMARY"],
                    [.. items.Select(static e => new[]
                    {
                        FormatUtcTime(e.CreatedAt),
                        e.Action,
                        e.ActorName ?? e.ActorAccountId ?? "-",
                        FormatTarget(e.TargetType, e.TargetId),
                        e.Summary ?? "-",
                    })]);
            }

            return CliExitCodes.Success;
        }
        catch (RelayException ex)
        {
            output.Error(ex.Message);
            return CliExitCodes.Error;
        }
    }

    private static async Task<(bool Ok, T? Value)> ExecuteWithAuthRetryAsync<T>(
        CliOutput output,
        Func<bool, CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        Func<RelayEndpoint, Task<T>> action,
        CancellationToken ct)
    {
        var endpoint = await getEndpoint(false, ct).ConfigureAwait(false);
        if (endpoint is null)
        {
            output.Error("Not signed in. Run 'octopus login' first.");
            return (false, default);
        }

        try
        {
            return (true, await action(endpoint).ConfigureAwait(false));
        }
        catch (RelayException ex) when (ex.Failure == RelayFailure.Unauthorized)
        {
            var fresh = await getEndpoint(true, ct).ConfigureAwait(false);
            if (fresh is not null && !string.Equals(fresh.Token, endpoint.Token, StringComparison.Ordinal))
            {
                return (true, await action(fresh).ConfigureAwait(false));
            }
            throw;
        }
    }

    private static bool TryParsePositiveRange(string raw, int min, int max, out int value) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
        && value >= min
        && value <= max;

    private static string FormatUtcTime(DateTimeOffset? value) =>
        value is { } ts
            ? ts.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            : "-";

    private static string FormatTarget(string? targetType, string? targetId)
    {
        if (!string.IsNullOrWhiteSpace(targetType) && !string.IsNullOrWhiteSpace(targetId))
        {
            return $"{targetType}:{targetId}";
        }
        return !string.IsNullOrWhiteSpace(targetId)
            ? targetId
            : !string.IsNullOrWhiteSpace(targetType)
                ? targetType
                : "-";
    }

    private static int UnknownSubcommand(CliOutput output, string sub)
    {
        output.Error($"Unknown team command '{sub}'. Run 'octopus team --help' for usage.");
        return CliExitCodes.Usage;
    }

    private static void PrintUsage(CliOutput output)
    {
        output.Info("""
            Usage: octopus team <subcommand> [arguments]

            Subcommands:
              list                                       List teams and your role
              machines <team-id>                         List shared cloud machines and access levels
              hosts <team-id>                            List self-hosted team hosts
              roles <team-id>                            List built-in and custom team roles
              groups <team-id>                           List team member groups
              presence <team-id>                         Show online team members and active hosts
              sessions <team-id>                         List shared team sessions
              approvals <team-id> [--approve|--deny ID]  List or resolve pending tool approvals
              activity <team-id> [--severity SEV]        Show unified control/execution/usage activity
              usage <team-id> [--days 7]                 Show team and member usage summary
              audit <team-id> [--limit 20]               Show recent team audit events
            """);
    }
}
