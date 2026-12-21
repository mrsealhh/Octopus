using Octopus.Cli;
using Octopus.Cli.Commands;
using Octopus.SignalForwarder;

// Multicall fast path (design/cli/01 §1.3): run agent hook/status-line signal forwarding without constructing DI.
if (IsSignalInvocation(args, out var signalArgs))
{
    try
    {
        return await Forwarder.RunAsync(
            signalArgs,
            SignalEnvironment.FromProcess(),
            Console.OpenStandardInput(),
            Console.OpenStandardOutput());
    }
    catch
    {
        return 0;
    }
}

if (!CliGlobalOptions.TryParse(args, out var global, out var parseError))
{
    Console.Error.WriteLine($"error: {parseError}");
    return CliExitCodes.Usage;
}

if (global.CommandArgs.Length == 0 || global.CommandArgs[0] is "-h" or "--help" or "help")
{
    PrintHelp();
    return CliExitCodes.Success;
}

var command = global.CommandArgs[0].ToLowerInvariant();
var subArgs = global.CommandArgs[1..];

await using var ctx = CliContext.Build(global);
using var cts = new CancellationTokenSource();

try
{
    return command switch
    {
        "version" or "--version" or "-v" => MaintenanceCommands.RunVersion(ctx),
        "login" => await AuthCommands.LoginAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "logout" => await AuthCommands.LogoutAsync(ctx, cts.Token).ConfigureAwait(false),
        "whoami" => await AuthCommands.WhoAmIAsync(ctx, cts.Token).ConfigureAwait(false),
        "daemon" => await DaemonCommands.RunDaemonGroupAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "service" => await DaemonCommands.RunServiceGroupAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "password" => await AccessCommands.RunPasswordAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "lan" => await AccessCommands.RunLanAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "pair" => await AccessCommands.RunPairAsync(ctx, cts.Token).ConfigureAwait(false),
        "devices" => await AccessCommands.RunDevicesAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "config" => await AccessCommands.RunConfigAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "hosts" => await RemoteCommands.RunHostsAsync(ctx, cts.Token).ConfigureAwait(false),
        "cloud" => await RemoteCommands.RunCloudAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "team" => await TeamCommands.RunTeamAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "attach" => await RemoteCommands.RunAttachAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "exec" => await RemoteCommands.RunExecAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "projects" => await WorkspaceCommands.RunProjectsAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "import" => await ImportCommands.RunAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "schedule" or "schedules" => await ScheduleCommands.RunAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "agents" => await WorkspaceCommands.RunAgentsAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "update" => await MaintenanceCommands.RunUpdateAsync(ctx, subArgs, cts.Token).ConfigureAwait(false),
        "doctor" => await MaintenanceCommands.RunDoctorAsync(ctx, cts.Token).ConfigureAwait(false),
        _ => UnknownCommand(ctx, command),
    };
}
catch (OperationCanceledException)
{
    return CliExitCodes.Error;
}
catch (Exception ex)
{
    ctx.Output.Error(ex.Message);
    return CliExitCodes.Error;
}

static bool IsSignalInvocation(string[] rawArgs, out string[] forwardedArgs)
{
    if (rawArgs.Length > 0 && rawArgs[0] == "__signal")
    {
        forwardedArgs = rawArgs[1..];
        return true;
    }

    var exeName = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
    if (string.Equals(exeName, "octopus-signal", StringComparison.OrdinalIgnoreCase))
    {
        forwardedArgs = rawArgs;
        return true;
    }

    forwardedArgs = [];
    return false;
}

static int UnknownCommand(CliContext ctx, string command)
{
    ctx.Output.Error($"Unknown command '{command}'. Run 'octopus --help' for usage.");
    return CliExitCodes.Usage;
}

static void PrintHelp()
{
    Console.WriteLine($"""
        Octopus CLI v{CliBuildInfo.VersionString} ({CliBuildInfo.UpdateTarget})
        Unified terminal, AI agent, and headless remote host CLI.

        USAGE
          octopus [global options] <command> [arguments]

        ACCOUNT
          login [--device-name <name>] [--server <url>]   Sign in via device code and enable relay
          logout                                          Sign out (keeps local data)
          whoami                                          Show signed-in account and device identity

        HEADLESS HOST & SERVICE
          daemon run|status|stop                          Run or manage the headless host daemon
          service install|uninstall|start|stop|restart|status
                                                          Manage the user-level background service
          password show|reset|set <8-chars>               Manage 8-character remote access password
          pair                                            Open a 5-minute pairing window
          lan on|off                                      Toggle LAN remote access listener
          devices list|revoke <device-id>                 Manage authorized client devices
          config trust-account [on|off]                   Toggle same-account auto-trust (default off)

        REMOTE & CLOUD
          hosts                                           List account hosts and paired machines
          attach <host> [project]                         Attach local TTY to a remote/cloud host
          exec <host> -- <command...>                     Run a command on a remote/cloud host
          cloud list|status|start|stop [machine]          Manage Octopus Cloud machines

        TEAM
          team list                                       List teams and your role
          team machines <team-id>                         List shared team cloud machines & access levels
          team usage <team-id> [--days 7]                 Show team and member usage summary
          team audit <team-id> [--limit 20]               Show recent team audit events

        LOCAL WORKSPACE & MAINTENANCE
          projects list|add <path>|remove <id>            Manage local projects
          import detect|orca|t3code [--dry-run]           One-click import from Orca or T3 Code
          schedule list|create|update|pause|resume|delete|runs|run
                                                          Manage project-level scheduled agent tasks
          agents list [--all]                             Detect installed coding agents
          update [--check|--now|--preview]                Check or apply ECDSA-signed CLI updates
          doctor                                          Diagnose environment, service, and auth
          version                                         Show version and target triple

        GLOBAL OPTIONS
          --json                 Machine-readable JSON output
          -q, --quiet            Suppress non-essential output
          --data-dir <dir>       Override data directory (or OCTOPUS_DATA_DIR)
          --server <url>         Override Octopus Server URL (or OCTOPUS_SERVER_URL)
        """);
}
