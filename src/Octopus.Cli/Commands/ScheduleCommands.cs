using System.Globalization;
using Octopus.Core.Projects;

namespace Octopus.Cli.Commands;

/// <summary>
/// Manages project-level scheduled agent tasks (<c>octopus schedule ...</c>, Issue #285).
/// Reads and writes <c>schedules.json</c> atomically with cross-process locking so the running desktop app picks up
/// additions, edits, pauses, resumes, deletes, and immediate run requests automatically.
/// </summary>
internal static class ScheduleCommands
{
    public static async Task<int> RunAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return CliExitCodes.Success;
        }

        var sub = args[0].ToLowerInvariant();
        var rest = args[1..];
        return sub switch
        {
            "list" or "ls" => await ListAsync(ctx, rest, ct).ConfigureAwait(false),
            "show" or "get" => await ShowAsync(ctx, rest, ct).ConfigureAwait(false),
            "create" or "add" => await CreateAsync(ctx, rest, ct).ConfigureAwait(false),
            "update" or "edit" => await UpdateAsync(ctx, rest, ct).ConfigureAwait(false),
            "pause" or "disable" => SetEnabled(ctx, rest, enabled: false),
            "resume" or "enable" => SetEnabled(ctx, rest, enabled: true),
            "delete" or "rm" or "remove" => Delete(ctx, rest),
            "runs" or "history" => Runs(ctx, rest),
            "run" or "trigger" => RunNow(ctx, rest),
            _ => UsageError(ctx, $"Unknown schedule subcommand '{args[0]}'. Run 'octopus schedule --help' for usage."),
        };
    }

    private static async Task<int> ListAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        string? projectArg = null;
        var listAll = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--project" or "-p":
                    if (i + 1 >= args.Length) return UsageError(ctx, "--project requires a value.");
                    projectArg = args[++i];
                    break;
                case "--all" or "-a":
                    listAll = true;
                    break;
                case "-h" or "--help":
                    PrintHelp();
                    return CliExitCodes.Success;
                default:
                    return UsageError(ctx, $"Unknown option '{args[i]}'.");
            }
        }

        var projectsDoc = await ctx.Projects.LoadAsync(ct).ConfigureAwait(false);
        var projectNames = projectsDoc.Projects.ToDictionary(p => p.Id, p => p.Name, StringComparer.Ordinal);
        string? filterProjectId = null;

        if (!string.IsNullOrWhiteSpace(projectArg))
        {
            var matched = ResolveProject(projectsDoc, projectArg);
            if (matched is null)
            {
                ctx.Output.Error($"Project '{projectArg}' not found.");
                return CliExitCodes.Error;
            }
            filterProjectId = matched.Id;
        }
        else if (!listAll)
        {
            // When called from inside a project directory (e.g. by an agent in a session), scope to that project if found.
            filterProjectId = ResolveProjectFromCwd(projectsDoc)?.Id;
        }

        ctx.Schedules.Load();
        var items = ctx.Schedules.Current.Schedules
            .Where(s => filterProjectId is null || string.Equals(s.ProjectId, filterProjectId, StringComparison.Ordinal))
            .Select(s => ToOutput(s, projectNames.GetValueOrDefault(s.ProjectId)))
            .ToArray();

        if (ctx.Global.Json)
        {
            ctx.Output.WriteJson(items, CliJsonContext.Default.ScheduleOutputArray);
            return CliExitCodes.Success;
        }

        if (items.Length == 0)
        {
            ctx.Output.Info(filterProjectId is null
                ? "No scheduled project tasks configured."
                : "No scheduled tasks configured for this project. Use --all to list across all projects.");
            return CliExitCodes.Success;
        }

        var rows = items.Select(s => new[]
        {
            s.Id,
            s.Enabled ? (s.IsCompleted ? "done" : "active") : (s.IsCompleted ? "done" : "paused"),
            s.ProjectName ?? s.ProjectId,
            s.AgentId,
            FormatScheduleCompact(s),
            s.NextRunAt?.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture) ?? "-",
            s.Title,
        }).ToList();

        ctx.Output.WriteTable(["ID", "STATE", "PROJECT", "AGENT", "SCHEDULE", "NEXT RUN", "TITLE"], rows);
        return CliExitCodes.Success;
    }

    private static async Task<int> ShowAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        if (args.Length < 1 || args[0] is "-h" or "--help")
        {
            PrintHelp();
            return args.Length < 1 ? CliExitCodes.Usage : CliExitCodes.Success;
        }

        ctx.Schedules.Load();
        var schedule = ctx.Schedules.Current.Schedules.FirstOrDefault(s => string.Equals(s.Id, args[0].Trim(), StringComparison.OrdinalIgnoreCase));
        if (schedule is null)
        {
            ctx.Output.Error($"Schedule '{args[0]}' not found.");
            return CliExitCodes.Error;
        }

        var projectsDoc = await ctx.Projects.LoadAsync(ct).ConfigureAwait(false);
        var projectName = projectsDoc.Projects.FirstOrDefault(p => p.Id == schedule.ProjectId)?.Name;
        var output = ToOutput(schedule, projectName);

        if (ctx.Global.Json)
        {
            ctx.Output.WriteJson(output, CliJsonContext.Default.ScheduleOutput);
            return CliExitCodes.Success;
        }

        WriteKeyValues(ctx.Output, [
            ("ID", output.Id),
            ("Title", output.Title),
            ("Project", output.ProjectName is not null ? $"{output.ProjectName} ({output.ProjectId})" : output.ProjectId),
            ("Agent", output.AgentId),
            ("Model", output.Model ?? "(default)"),
            ("Effort", output.Effort ?? "(default)"),
            ("Schedule", FormatScheduleCompact(output)),
            ("TimeZone", output.TimeZoneId),
            ("Misfire", output.MisfirePolicy),
            ("State", output.Enabled ? (output.IsCompleted ? "completed" : "active") : (output.IsCompleted ? "completed" : "paused")),
            ("Next Run", output.NextRunAt?.ToString("O", CultureInfo.InvariantCulture) ?? "-"),
            ("Last Run", output.LastRunAt?.ToString("O", CultureInfo.InvariantCulture) ?? "-"),
            ("Last Status", output.LastRunStatus ?? "-"),
            ("Runs", output.RunCount.ToString(CultureInfo.InvariantCulture)),
            ("Prompt", output.Prompt),
        ]);
        return CliExitCodes.Success;
    }

    private static void WriteKeyValues(CliOutput output, IReadOnlyList<(string Key, string Value)> pairs)
    {
        var width = 0;
        foreach (var (key, _) in pairs)
        {
            if (key.Length > width) width = key.Length;
        }
        foreach (var (key, value) in pairs)
        {
            output.Info($"{key.PadRight(width)}  {value}");
        }
    }

    private static async Task<int> CreateAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintHelp();
            return args.Length == 0 ? CliExitCodes.Usage : CliExitCodes.Success;
        }

        if (!TryParseCreateOrUpdateFlags(args, isUpdate: false, out var parsed, out var error))
        {
            return UsageError(ctx, error!);
        }

        var projectsDoc = await ctx.Projects.LoadAsync(ct).ConfigureAwait(false);
        var project = !string.IsNullOrWhiteSpace(parsed.ProjectArg)
            ? ResolveProject(projectsDoc, parsed.ProjectArg)
            : ResolveProjectFromCwd(projectsDoc);

        if (project is null)
        {
            ctx.Output.Error(string.IsNullOrWhiteSpace(parsed.ProjectArg)
                ? "Could not infer a registered Octopus project from the current directory. Pass --project <id|name|path>."
                : $"Project '{parsed.ProjectArg}' not found.");
            return CliExitCodes.Error;
        }

        if (string.IsNullOrWhiteSpace(parsed.AgentId))
        {
            return UsageError(ctx, "--agent <agentId> is required.");
        }
        if (ctx.AgentCatalog.Find(parsed.AgentId) is null)
        {
            return UsageError(ctx, $"Unknown agent '{parsed.AgentId}'. Run 'octopus agents list --all' to inspect available agents.");
        }
        if (string.IsNullOrWhiteSpace(parsed.Prompt))
        {
            return UsageError(ctx, "--prompt <text> is required.");
        }
        if (parsed.Kind is null)
        {
            return UsageError(ctx, "Specify one trigger: --once <datetime>, --daily <HH:mm>, --weekly <days@HH:mm>, or --cron \"<5-field>\".");
        }

        var tzId = string.IsNullOrWhiteSpace(parsed.TimeZoneId) ? TimeZoneInfo.Local.Id : parsed.TimeZoneId.Trim();
        if (!ProjectScheduleCalculator.TryResolveTimeZone(tzId, out var tz))
        {
            return UsageError(ctx, $"Unknown timezone '{tzId}'.");
        }

        DateTimeOffset? runAt = null;
        if (parsed.Kind == ProjectScheduleKind.Once)
        {
            if (!ProjectScheduleCalculator.TryParseRunAt(parsed.OnceRaw, tz, out var dt))
            {
                return UsageError(ctx, $"Invalid --once date/time '{parsed.OnceRaw}'. Example: '2026-12-10 09:00' or ISO-8601.");
            }
            runAt = dt;
        }

        var now = DateTimeOffset.UtcNow;
        var schedule = new ProjectSchedule
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            ProjectId = project.Id,
            Title = string.IsNullOrWhiteSpace(parsed.Title) ? DefaultTitle(parsed.Prompt) : parsed.Title.Trim(),
            AgentId = parsed.AgentId.Trim(),
            Model = string.IsNullOrWhiteSpace(parsed.Model) ? null : parsed.Model.Trim(),
            Effort = string.IsNullOrWhiteSpace(parsed.Effort) ? null : parsed.Effort.Trim(),
            Prompt = parsed.Prompt.Trim(),
            Kind = parsed.Kind.Value,
            RunAt = runAt,
            TimeOfDay = parsed.TimeOfDay,
            DaysOfWeek = parsed.DaysOfWeek,
            Cron = parsed.Cron,
            TimeZoneId = tzId,
            MisfirePolicy = parsed.MisfirePolicy ?? ProjectScheduleMisfirePolicy.Skip,
            Enabled = !parsed.Paused,
            IsCompleted = false,
            CreatedBy = "cli",
            CreatedAt = now,
            UpdatedAt = now,
        };

        if (!ProjectScheduleCalculator.TryValidateTrigger(schedule, out _, out var triggerError))
        {
            return UsageError(ctx, triggerError ?? "Invalid schedule trigger.");
        }
        schedule.NextRunAt = ProjectScheduleCalculator.ComputeNextRun(schedule, now);

        ctx.Schedules.Update(doc => doc.Schedules.Add(schedule));
        var output = ToOutput(schedule, project.Name);

        if (ctx.Global.Json)
        {
            ctx.Output.WriteJson(output, CliJsonContext.Default.ScheduleOutput);
        }
        else
        {
            ctx.Output.Info($"Created schedule {output.Id} for project '{project.Name}' (next run: {output.NextRunAt?.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture) ?? "paused"}).");
        }
        return CliExitCodes.Success;
    }

    private static async Task<int> UpdateAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        if (args.Length < 2 || args[0] is "-h" or "--help")
        {
            PrintHelp();
            return args.Length < 2 ? CliExitCodes.Usage : CliExitCodes.Success;
        }

        var id = args[0].Trim();
        if (!TryParseCreateOrUpdateFlags(args[1..], isUpdate: true, out var parsed, out var error))
        {
            return UsageError(ctx, error!);
        }

        if (!string.IsNullOrWhiteSpace(parsed.AgentId) && ctx.AgentCatalog.Find(parsed.AgentId) is null)
        {
            return UsageError(ctx, $"Unknown agent '{parsed.AgentId}'.");
        }

        var projectsDoc = await ctx.Projects.LoadAsync(ct).ConfigureAwait(false);
        Project? newProject = null;
        if (!string.IsNullOrWhiteSpace(parsed.ProjectArg))
        {
            newProject = ResolveProject(projectsDoc, parsed.ProjectArg);
            if (newProject is null)
            {
                ctx.Output.Error($"Project '{parsed.ProjectArg}' not found.");
                return CliExitCodes.Error;
            }
        }

        string? validationError = null;
        ProjectSchedule? updated = null;
        var now = DateTimeOffset.UtcNow;

        ctx.Schedules.TryUpdate(doc =>
        {
            var s = doc.Schedules.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (s is null) return false;

            if (newProject is not null) s.ProjectId = newProject.Id;
            if (!string.IsNullOrWhiteSpace(parsed.Title)) s.Title = parsed.Title.Trim();
            if (!string.IsNullOrWhiteSpace(parsed.AgentId)) s.AgentId = parsed.AgentId.Trim();
            if (parsed.ModelSet) s.Model = string.IsNullOrWhiteSpace(parsed.Model) ? null : parsed.Model.Trim();
            if (parsed.EffortSet) s.Effort = string.IsNullOrWhiteSpace(parsed.Effort) ? null : parsed.Effort.Trim();
            if (!string.IsNullOrWhiteSpace(parsed.Prompt)) s.Prompt = parsed.Prompt.Trim();
            if (parsed.MisfirePolicy is { } mp) s.MisfirePolicy = mp;

            var tzId = !string.IsNullOrWhiteSpace(parsed.TimeZoneId) ? parsed.TimeZoneId.Trim() : s.TimeZoneId;
            if (!ProjectScheduleCalculator.TryResolveTimeZone(tzId, out var tz))
            {
                validationError = $"Unknown timezone '{tzId}'.";
                return false;
            }
            s.TimeZoneId = tzId;

            if (parsed.Kind is { } kind)
            {
                s.Kind = kind;
                s.RunAt = null;
                s.TimeOfDay = null;
                s.DaysOfWeek = null;
                s.Cron = null;
                if (kind == ProjectScheduleKind.Once)
                {
                    if (!ProjectScheduleCalculator.TryParseRunAt(parsed.OnceRaw, tz, out var dt))
                    {
                        validationError = $"Invalid --once date/time '{parsed.OnceRaw}'.";
                        return false;
                    }
                    s.RunAt = dt;
                    if (dt > now)
                    {
                        s.IsCompleted = false;
                        s.LastTriggeredScheduledAt = null;
                    }
                }
                else if (kind == ProjectScheduleKind.Daily)
                {
                    s.TimeOfDay = parsed.TimeOfDay;
                    s.IsCompleted = false;
                }
                else if (kind == ProjectScheduleKind.Weekly)
                {
                    s.TimeOfDay = parsed.TimeOfDay;
                    s.DaysOfWeek = parsed.DaysOfWeek;
                    s.IsCompleted = false;
                }
                else if (kind == ProjectScheduleKind.Cron)
                {
                    s.Cron = parsed.Cron;
                    s.IsCompleted = false;
                }
            }

            if (!ProjectScheduleCalculator.TryValidateTrigger(s, out _, out var trigErr))
            {
                validationError = trigErr ?? "Invalid trigger.";
                return false;
            }

            s.UpdatedAt = now;
            s.NextRunAt = ProjectScheduleCalculator.ComputeNextRun(s, now);
            updated = s;
            return true;
        });

        if (validationError is not null) return UsageError(ctx, validationError);
        if (updated is null)
        {
            ctx.Output.Error($"Schedule '{id}' not found.");
            return CliExitCodes.Error;
        }

        var projectName = projectsDoc.Projects.FirstOrDefault(p => p.Id == updated.ProjectId)?.Name;
        var output = ToOutput(updated, projectName);
        if (ctx.Global.Json)
        {
            ctx.Output.WriteJson(output, CliJsonContext.Default.ScheduleOutput);
        }
        else
        {
            ctx.Output.Info($"Updated schedule {output.Id} (next run: {output.NextRunAt?.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture) ?? "paused"}).");
        }
        return CliExitCodes.Success;
    }

    private static int SetEnabled(CliContext ctx, string[] args, bool enabled)
    {
        if (args.Length < 1 || args[0] is "-h" or "--help")
        {
            PrintHelp();
            return args.Length < 1 ? CliExitCodes.Usage : CliExitCodes.Success;
        }

        var id = args[0].Trim();
        var now = DateTimeOffset.UtcNow;
        ProjectSchedule? target = null;
        var changed = ctx.Schedules.TryUpdate(doc =>
        {
            var s = doc.Schedules.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (s is null) return false;
            s.Enabled = enabled;
            s.UpdatedAt = now;
            if (enabled)
            {
                if (s.IsRecurring || (s.RunAt is { } runAt && runAt > now)) s.IsCompleted = false;
                s.NextRunAt = ProjectScheduleCalculator.ComputeNextRun(s, now);
            }
            else
            {
                s.NextRunAt = null;
            }
            target = s;
            return true;
        });

        if (!changed || target is null)
        {
            ctx.Output.Error($"Schedule '{id}' not found.");
            return CliExitCodes.Error;
        }

        if (ctx.Global.Json)
        {
            ctx.Output.WriteJson(ToOutput(target, null), CliJsonContext.Default.ScheduleOutput);
        }
        else
        {
            ctx.Output.Info(enabled ? $"Resumed schedule {target.Id}." : $"Paused schedule {target.Id}.");
        }
        return CliExitCodes.Success;
    }

    private static int Delete(CliContext ctx, string[] args)
    {
        if (args.Length < 1 || args[0] is "-h" or "--help")
        {
            PrintHelp();
            return args.Length < 1 ? CliExitCodes.Usage : CliExitCodes.Success;
        }

        var id = args[0].Trim();
        var removed = ctx.Schedules.TryUpdate(doc =>
            doc.Schedules.RemoveAll(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)) > 0);
        if (!removed)
        {
            ctx.Output.Error($"Schedule '{id}' not found.");
            return CliExitCodes.Error;
        }

        if (ctx.Global.Json)
        {
            ctx.Output.WriteJson(new SimpleOkOutput(true, $"Deleted schedule {id}"), CliJsonContext.Default.SimpleOkOutput);
        }
        else
        {
            ctx.Output.Info($"Deleted schedule {id}.");
        }
        return CliExitCodes.Success;
    }

    private static int Runs(CliContext ctx, string[] args)
    {
        if (args.Length < 1 || args[0] is "-h" or "--help")
        {
            PrintHelp();
            return args.Length < 1 ? CliExitCodes.Usage : CliExitCodes.Success;
        }

        var id = args[0].Trim();
        var limit = 20;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] is "--limit" or "-n")
            {
                if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit <= 0)
                {
                    return UsageError(ctx, "--limit requires a positive integer.");
                }
            }
            else
            {
                return UsageError(ctx, $"Unknown option '{args[i]}'.");
            }
        }

        ctx.Schedules.Load();
        var s = ctx.Schedules.Current.Schedules.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        if (s is null)
        {
            ctx.Output.Error($"Schedule '{id}' not found.");
            return CliExitCodes.Error;
        }

        var runs = s.RecentRuns
            .OrderByDescending(r => r.ExecutedAt)
            .Take(limit)
            .Select(r => new ScheduleRunOutput(
                r.Id,
                r.ScheduledAt,
                r.ExecutedAt,
                r.Status.ToString().ToLowerInvariant(),
                r.SessionItemId,
                r.Summary,
                r.Error))
            .ToArray();

        if (ctx.Global.Json)
        {
            ctx.Output.WriteJson(runs, CliJsonContext.Default.ScheduleRunOutputArray);
            return CliExitCodes.Success;
        }

        if (runs.Length == 0)
        {
            ctx.Output.Info($"No runs recorded yet for schedule {s.Id}.");
            return CliExitCodes.Success;
        }

        var rows = runs.Select(r => new[]
        {
            r.Id,
            r.Status,
            r.ExecutedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
            r.SessionItemId ?? "-",
            r.Error ?? r.Summary ?? "-",
        }).ToList();
        ctx.Output.WriteTable(["RUN ID", "STATUS", "EXECUTED AT", "SESSION", "RESULT"], rows);
        return CliExitCodes.Success;
    }

    private static int RunNow(CliContext ctx, string[] args)
    {
        if (args.Length < 1 || args[0] is "-h" or "--help")
        {
            PrintHelp();
            return args.Length < 1 ? CliExitCodes.Usage : CliExitCodes.Success;
        }

        var id = args[0].Trim();
        var now = DateTimeOffset.UtcNow;
        var found = ctx.Schedules.TryUpdate(doc =>
        {
            var s = doc.Schedules.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (s is null) return false;
            s.RunNowRequestedAt = now;
            return true;
        });

        if (!found)
        {
            ctx.Output.Error($"Schedule '{id}' not found.");
            return CliExitCodes.Error;
        }

        if (ctx.Global.Json)
        {
            ctx.Output.WriteJson(new SimpleOkOutput(true, $"Queued immediate run for schedule {id}. Running Octopus Desktop will start it right away."), CliJsonContext.Default.SimpleOkOutput);
        }
        else
        {
            ctx.Output.Info($"Queued immediate run for schedule {id} (picked up immediately by running Octopus Desktop).");
        }
        return CliExitCodes.Success;
    }

    private sealed class ParsedScheduleArgs
    {
        public string? ProjectArg { get; set; }
        public string? Title { get; set; }
        public string? AgentId { get; set; }
        public string? Model { get; set; }
        public bool ModelSet { get; set; }
        public string? Effort { get; set; }
        public bool EffortSet { get; set; }
        public string? Prompt { get; set; }
        public ProjectScheduleKind? Kind { get; set; }
        public string? OnceRaw { get; set; }
        public string? TimeOfDay { get; set; }
        public List<int>? DaysOfWeek { get; set; }
        public string? Cron { get; set; }
        public string? TimeZoneId { get; set; }
        public ProjectScheduleMisfirePolicy? MisfirePolicy { get; set; }
        public bool Paused { get; set; }
    }

    private static bool TryParseCreateOrUpdateFlags(string[] args, bool isUpdate, out ParsedScheduleArgs parsed, out string? error)
    {
        parsed = new ParsedScheduleArgs();
        error = null;
        string? explicitDays = null;

        for (var i = 0; i < args.Length; i++)
        {
            var flag = args[i];
            string? NextVal() => i + 1 < args.Length ? args[++i] : null;

            switch (flag)
            {
                case "--project" or "-p":
                    if (NextVal() is not { } p) { error = "--project requires a value."; return false; }
                    parsed.ProjectArg = p;
                    break;
                case "--title" or "-t":
                    if (NextVal() is not { } t) { error = "--title requires a value."; return false; }
                    parsed.Title = t;
                    break;
                case "--agent" or "-a":
                    if (NextVal() is not { } a) { error = "--agent requires a value."; return false; }
                    parsed.AgentId = a;
                    break;
                case "--model" or "-m":
                    if (NextVal() is not { } m) { error = "--model requires a value."; return false; }
                    parsed.Model = m;
                    parsed.ModelSet = true;
                    break;
                case "--effort" or "-e":
                    if (NextVal() is not { } e) { error = "--effort requires a value."; return false; }
                    parsed.Effort = e;
                    parsed.EffortSet = true;
                    break;
                case "--prompt":
                    if (NextVal() is not { } pr) { error = "--prompt requires a value."; return false; }
                    parsed.Prompt = pr;
                    break;
                case "--once":
                    if (parsed.Kind is not null) { error = "Specify only one of --once, --daily, --weekly, or --cron."; return false; }
                    if (NextVal() is not { } once) { error = "--once requires a date/time value."; return false; }
                    parsed.Kind = ProjectScheduleKind.Once;
                    parsed.OnceRaw = once;
                    break;
                case "--daily":
                    if (parsed.Kind is not null) { error = "Specify only one of --once, --daily, --weekly, or --cron."; return false; }
                    if (NextVal() is not { } daily) { error = "--daily requires HH:mm (e.g. 09:00)."; return false; }
                    parsed.Kind = ProjectScheduleKind.Daily;
                    parsed.TimeOfDay = daily;
                    break;
                case "--weekly":
                    if (parsed.Kind is not null) { error = "Specify only one of --once, --daily, --weekly, or --cron."; return false; }
                    if (NextVal() is not { } weekly) { error = "--weekly requires <days@HH:mm> (e.g. mon,wed,fri@09:00) or <HH:mm> with --days."; return false; }
                    parsed.Kind = ProjectScheduleKind.Weekly;
                    var atIdx = weekly.IndexOf('@');
                    if (atIdx >= 0)
                    {
                        explicitDays = weekly[..atIdx];
                        parsed.TimeOfDay = weekly[(atIdx + 1)..];
                    }
                    else
                    {
                        parsed.TimeOfDay = weekly;
                    }
                    break;
                case "--days":
                    if (NextVal() is not { } days) { error = "--days requires a comma-separated day list (e.g. mon,wed,fri or 1,3,5)."; return false; }
                    explicitDays = days;
                    break;
                case "--cron":
                    if (parsed.Kind is not null) { error = "Specify only one of --once, --daily, --weekly, or --cron."; return false; }
                    if (NextVal() is not { } cron) { error = "--cron requires a 5-field cron expression."; return false; }
                    parsed.Kind = ProjectScheduleKind.Cron;
                    parsed.Cron = cron;
                    break;
                case "--tz" or "--timezone":
                    if (NextVal() is not { } tz) { error = "--tz requires a timezone id (e.g. Asia/Shanghai or UTC)."; return false; }
                    parsed.TimeZoneId = tz;
                    break;
                case "--misfire":
                    if (NextVal() is not { } mp) { error = "--misfire requires 'skip' or 'run_once'."; return false; }
                    if (string.Equals(mp, "skip", StringComparison.OrdinalIgnoreCase))
                    {
                        parsed.MisfirePolicy = ProjectScheduleMisfirePolicy.Skip;
                    }
                    else if (string.Equals(mp, "run_once", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(mp, "runOnce", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(mp, "catchup", StringComparison.OrdinalIgnoreCase))
                    {
                        parsed.MisfirePolicy = ProjectScheduleMisfirePolicy.RunOnce;
                    }
                    else
                    {
                        error = $"Unknown --misfire policy '{mp}'. Expected 'skip' or 'run_once'.";
                        return false;
                    }
                    break;
                case "--paused" when !isUpdate:
                    parsed.Paused = true;
                    break;
                default:
                    error = $"Unknown option '{flag}'.";
                    return false;
            }
        }

        if (parsed.Kind == ProjectScheduleKind.Weekly)
        {
            if (string.IsNullOrWhiteSpace(explicitDays))
            {
                error = "--weekly requires days (e.g. --weekly mon,wed,fri@09:00 or --weekly 09:00 --days weekdays).";
                return false;
            }
            if (!ProjectScheduleCalculator.TryParseDaysOfWeek(explicitDays, out var days))
            {
                error = $"Invalid weekday list '{explicitDays}'. Use mon..sun, 0..6, weekdays, or weekends.";
                return false;
            }
            parsed.DaysOfWeek = days;
        }

        return true;
    }

    private static Project? ResolveProject(ProjectsDocument doc, string query)
    {
        var trimmed = query.Trim();
        var byId = doc.Projects.FirstOrDefault(p => string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase));
        if (byId is not null) return byId;

        var byName = doc.Projects.FirstOrDefault(p => string.Equals(p.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        if (byName is not null) return byName;

        string fullQuery;
        try { fullQuery = Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch (Exception) { return null; }

        var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return doc.Projects.FirstOrDefault(p =>
            !string.IsNullOrWhiteSpace(p.Path)
            && string.Equals(p.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), fullQuery, cmp));
    }

    private static Project? ResolveProjectFromCwd(ProjectsDocument doc)
    {
        var cwd = Environment.CurrentDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        Project? best = null;
        foreach (var p in doc.Projects)
        {
            if (string.IsNullOrWhiteSpace(p.Path) || !ProjectLocation.IsOnThisComputer(p)) continue;
            var root = p.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var isSame = string.Equals(cwd, root, cmp);
            var isChild = cwd.StartsWith(root + Path.DirectorySeparatorChar, cmp);
            if ((isSame || isChild) && (best is null || root.Length > best.Path.Length))
            {
                best = p;
            }
        }
        return best;
    }

    private static ScheduleOutput ToOutput(ProjectSchedule s, string? projectName) => new(
        s.Id,
        s.ProjectId,
        projectName,
        s.Title,
        s.AgentId,
        s.Model,
        s.Effort,
        s.Prompt,
        s.Kind.ToString().ToLowerInvariant(),
        s.RunAt,
        s.TimeOfDay,
        s.DaysOfWeek?.ToArray(),
        s.Cron,
        s.TimeZoneId,
        s.MisfirePolicy == ProjectScheduleMisfirePolicy.RunOnce ? "run_once" : "skip",
        s.Enabled,
        s.IsCompleted,
        s.NextRunAt,
        s.LastRunAt,
        s.LastRunStatus?.ToString().ToLowerInvariant(),
        s.LastRunError,
        s.LastSessionItemId,
        s.RunCount,
        s.CreatedBy,
        s.CreatedAt);

    private static string FormatScheduleCompact(ScheduleOutput s) => s.Kind switch
    {
        "once" => $"once {s.RunAt?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "?"} ({s.TimeZoneId})",
        "daily" => $"daily {s.TimeOfDay} ({s.TimeZoneId})",
        "weekly" => $"weekly {string.Join(',', s.DaysOfWeek ?? [])}@{s.TimeOfDay} ({s.TimeZoneId})",
        "cron" => $"cron \"{s.Cron}\" ({s.TimeZoneId})",
        _ => s.Kind,
    };

    private static string DefaultTitle(string prompt)
    {
        var single = prompt.Trim().ReplaceLineEndings(" ");
        return single.Length <= 48 ? single : single[..48] + "…";
    }

    private static int UsageError(CliContext ctx, string message)
    {
        ctx.Output.Error(message);
        return CliExitCodes.Usage;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            Manage project-level scheduled agent tasks.

            USAGE
              octopus schedule list [--project <id|name|path>] [--all] [--json]
              octopus schedule show <id> [--json]
              octopus schedule create --agent <agentId> --prompt <text>
                                      [--project <id|name|path>] [--title <text>]
                                      (--once <datetime> | --daily <HH:mm> | --weekly <days@HH:mm> | --cron "<5-field>")
                                      [--tz <iana-timezone>] [--model <id>] [--effort <id>]
                                      [--misfire skip|run_once] [--paused] [--json]
              octopus schedule update <id> [options...] [--json]
              octopus schedule pause <id> [--json]
              octopus schedule resume <id> [--json]
              octopus schedule delete <id> [--json]
              octopus schedule runs <id> [--limit 20] [--json]
              octopus schedule run <id> [--json]

            EXAMPLES
              octopus schedule create --agent claude --daily 09:00 --tz Asia/Shanghai \
                --title "Daily change summary" --prompt "Review recent git changes and write a brief summary."
              octopus schedule create --agent codex --weekly mon,wed,fri@10:30 --misfire run_once \
                --prompt "Run test suite and report any regressions."
              octopus schedule list --json
            """);
    }
}
