using System.Globalization;
using Octopus.Core.Import;

namespace Octopus.Cli.Commands;

internal static class ImportCommands
{
    public static async Task<int> RunAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return CliExitCodes.Success;
        }

        var sub = args[0].Trim().ToLowerInvariant();
        if (sub == "detect")
        {
            return RunDetect(ctx);
        }

        if (!ExternalImportSourceKinds.TryParse(sub, out var kind))
        {
            ctx.Output.Error($"Unknown import source '{args[0]}'. Expected 'detect', 'orca', or 't3code'.");
            return CliExitCodes.Usage;
        }

        string? customPath = null;
        string? profileId = null;
        var days = ExternalImportDefaults.SessionMaxAgeDays;
        var dryRun = false;
        var includeGroups = true;
        var includeWorkspaces = true;
        var includeRunConfigs = true;
        var includeSessions = true;
        var includeBots = true;
        var includeSettings = false;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path" when i + 1 < args.Length:
                    customPath = args[++i];
                    break;
                case "--profile" when i + 1 < args.Length:
                    profileId = args[++i];
                    break;
                case "--days" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out days) || days < 0)
                    {
                        ctx.Output.Error("--days must be a non-negative integer.");
                        return CliExitCodes.Usage;
                    }
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--include-settings":
                    includeSettings = true;
                    break;
                case "--no-groups":
                    includeGroups = false;
                    break;
                case "--no-worktrees":
                case "--no-workspaces":
                    includeWorkspaces = false;
                    break;
                case "--no-scripts":
                    includeRunConfigs = false;
                    break;
                case "--no-sessions":
                    includeSessions = false;
                    break;
                case "--no-bots":
                    includeBots = false;
                    break;
                case "-h":
                case "--help":
                    PrintUsage();
                    return CliExitCodes.Success;
                default:
                    ctx.Output.Error($"Unknown option '{args[i]}'. Run 'octopus import --help' for usage.");
                    return CliExitCodes.Usage;
            }
        }

        await ctx.ProjectService.LoadAsync().ConfigureAwait(false);
        var scan = await ctx.ExternalImport
            .ScanAsync(kind, customPath, profileId, days, ct)
            .ConfigureAwait(false);

        if (dryRun)
        {
            var scanOut = new ImportScanOutput(
                ExternalImportSourceKinds.ToId(kind),
                scan.RootPath,
                scan.ProfileId,
                scan.Projects.Count,
                scan.ExistingOnDiskProjectCount,
                scan.Groups.Count,
                scan.TotalWorkspaceCount,
                scan.TotalRunConfigurationCount,
                scan.TotalSessionCount,
                scan.Bots.Count,
                scan.Settings?.HasAnyValue ?? false,
                [.. scan.Warnings]);

            if (ctx.Output.IsJson)
            {
                ctx.Output.WriteJson(scanOut, CliJsonContext.Default.ImportScanOutput);
            }
            else
            {
                ctx.Output.Info($"Dry run for {ExternalImportSourceKinds.DisplayName(kind)} ({scan.RootPath})");
                ctx.Output.WriteTable(
                    ["CATEGORY", "COUNT"],
                    [
                        ["Projects (on disk / total)", $"{scan.ExistingOnDiskProjectCount} / {scan.Projects.Count}"],
                        ["Project groups", scan.Groups.Count.ToString(CultureInfo.InvariantCulture)],
                        ["Git worktrees", scan.TotalWorkspaceCount.ToString(CultureInfo.InvariantCulture)],
                        ["Run scripts", scan.TotalRunConfigurationCount.ToString(CultureInfo.InvariantCulture)],
                        [$"Active sessions (<= {days}d)", scan.TotalSessionCount.ToString(CultureInfo.InvariantCulture)],
                        ["Bots", scan.Bots.Count.ToString(CultureInfo.InvariantCulture)],
                        ["Preferences available", (scan.Settings?.HasAnyValue ?? false) ? "yes" : "no"],
                    ]);
                foreach (var w in scan.Warnings)
                {
                    ctx.Output.Warn(w);
                }
            }
            return CliExitCodes.Success;
        }

        var selection = new ExternalImportSelection
        {
            IncludeGroups = includeGroups,
            IncludeWorkspaces = includeWorkspaces,
            IncludeRunConfigurations = includeRunConfigs,
            IncludeSessions = includeSessions,
            IncludeBots = includeBots,
            IncludeSettings = includeSettings,
        };

        var result = await ctx.ExternalImport
            .ExecuteAsync(scan, selection, ct)
            .ConfigureAwait(false);

        var execOut = new ImportExecutionOutput(
            ExternalImportSourceKinds.ToId(kind),
            result.ProjectsAdded,
            result.ProjectsMerged,
            result.ProjectsSkipped,
            result.GroupsAdded,
            result.WorkspacesAdded,
            result.WorkspacesSkipped,
            result.RunConfigurationsAdded,
            result.RunConfigurationsSkipped,
            result.SessionsAdded,
            result.SessionsSkipped,
            result.BotsAdded,
            result.BotsSkipped,
            result.SettingsApplied,
            [.. result.Warnings]);

        if (ctx.Output.IsJson)
        {
            ctx.Output.WriteJson(execOut, CliJsonContext.Default.ImportExecutionOutput);
        }
        else
        {
            ctx.Output.Ok($"Imported from {ExternalImportSourceKinds.DisplayName(kind)}:");
            ctx.Output.WriteTable(
                ["CATEGORY", "ADDED", "MERGED/SKIPPED"],
                [
                    ["Projects", result.ProjectsAdded.ToString(CultureInfo.InvariantCulture), $"{result.ProjectsMerged} merged, {result.ProjectsSkipped} skipped"],
                    ["Groups", result.GroupsAdded.ToString(CultureInfo.InvariantCulture), "-"],
                    ["Worktrees", result.WorkspacesAdded.ToString(CultureInfo.InvariantCulture), $"{result.WorkspacesSkipped} skipped"],
                    ["Run scripts", result.RunConfigurationsAdded.ToString(CultureInfo.InvariantCulture), $"{result.RunConfigurationsSkipped} skipped"],
                    ["Sessions", result.SessionsAdded.ToString(CultureInfo.InvariantCulture), $"{result.SessionsSkipped} skipped"],
                    ["Bots", result.BotsAdded.ToString(CultureInfo.InvariantCulture), $"{result.BotsSkipped} skipped"],
                    ["Preferences", result.SettingsApplied.ToString(CultureInfo.InvariantCulture), includeSettings ? "applied" : "opt-in disabled"],
                ]);
            foreach (var w in result.Warnings)
            {
                ctx.Output.Warn(w);
            }
        }
        return CliExitCodes.Success;
    }

    private static int RunDetect(CliContext ctx)
    {
        var detections = ctx.ExternalImport.DetectAll();
        var outputs = detections
            .Select(static d => new ImportDetectionOutput(
                ExternalImportSourceKinds.ToId(d.Kind),
                d.DisplayName,
                d.IsDetected,
                d.ResolvedRootPath,
                [.. d.Profiles.Select(static p => p.Id)]))
            .ToArray();

        if (ctx.Output.IsJson)
        {
            ctx.Output.WriteJson(outputs, CliJsonContext.Default.ImportDetectionOutputArray);
        }
        else
        {
            ctx.Output.WriteTable(
                ["SOURCE", "DETECTED", "PROFILES", "PATH"],
                [.. outputs.Select(static o => new[]
                {
                    o.Source,
                    o.Detected ? "yes" : "no",
                    o.Profiles.Length > 0 ? string.Join(", ", o.Profiles) : "-",
                    o.RootPath ?? "-",
                })]);
        }
        return CliExitCodes.Success;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            USAGE
              octopus import detect
              octopus import <orca|t3code> [options]

            OPTIONS
              --path <dir>          Custom Orca or T3 Code data directory (or SQLite file)
              --profile <id>        Orca profile id (defaults to active profile)
              --days <n>            Active session lookback window in days (default: 14)
              --dry-run             Preview what would be imported without modifying Octopus
              --include-settings    Also import optional terminal/cleanup/CLI preferences
              --no-groups           Skip project groups
              --no-worktrees        Skip git worktrees
              --no-scripts          Skip project run scripts
              --no-sessions         Skip active agent sessions
              --no-bots             Skip Orca bots
            """);
    }
}
