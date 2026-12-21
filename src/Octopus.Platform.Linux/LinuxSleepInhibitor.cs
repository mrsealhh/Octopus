using System.ComponentModel;
using System.Diagnostics;

namespace Octopus.Platform.Linux;

/// <summary>
/// Prevents idle sleep on Linux desktops and systemd workstations using <c>gnome-session-inhibit</c> (GNOME),
/// <c>kde-inhibit</c> (KDE Plasma), or <c>systemd-inhibit --what=idle</c> (systemd-logind / Wayland / XFCE /
/// general). The inhibitor wraps <c>cat</c> with a piped stdin stream so closing stdin releases the lock cleanly and
/// an unexpected crash or <c>SIGKILL</c> delivers EOF to <c>cat</c>, preventing orphaned sleep locks.
/// </summary>
public sealed class LinuxSleepInhibitor : ISleepInhibitor
{
    private const string Who = "Octopus";
    private const string FallbackPath = "/usr/local/bin:/usr/bin:/bin";
    private const int GracefulExitTimeoutMs = 200;

    private readonly object _gate = new();
    private readonly IExecutableLocator _executables;
    private readonly ILinuxInhibitorProcessStarter _processStarter;
    private readonly string? _desktopEnv;
    private readonly string? _pathOverride;
    private ILinuxInhibitorProcess? _activeProcess;
    private string? _activeReason;
    private bool _disposed;

    public LinuxSleepInhibitor(IExecutableLocator executables)
        : this(executables, processStarter: null, desktopEnvironment: null, pathOverride: null)
    {
    }

    internal LinuxSleepInhibitor(
        IExecutableLocator executables,
        ILinuxInhibitorProcessStarter? processStarter = null,
        string? desktopEnvironment = null,
        string? pathOverride = null)
    {
        _executables = executables;
        _processStarter = processStarter ?? SystemLinuxInhibitorProcessStarter.Instance;
        _desktopEnv = desktopEnvironment;
        _pathOverride = pathOverride;
    }

    public bool IsSupported
    {
        get
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }
            }
            return BuildCandidates(ISleepInhibitor.DefaultReason).Count > 0;
        }
    }

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && _activeProcess is { HasExited: false };
            }
        }
    }

    public bool SetActive(bool active, string? reason = null)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return !active;
            }

            if (!active)
            {
                ReleaseLocked();
                return true;
            }

            var effectiveReason = string.IsNullOrWhiteSpace(reason) ? ISleepInhibitor.DefaultReason : reason.Trim();
            if (_activeProcess is { HasExited: false })
            {
                if (string.Equals(_activeReason, effectiveReason, StringComparison.Ordinal))
                {
                    return true;
                }

                // Swap seamlessly so there is no uninhibited gap while updating the reason.
                if (TryStartCandidate(effectiveReason, out var replacement))
                {
                    var previous = _activeProcess;
                    _activeProcess = replacement;
                    _activeReason = effectiveReason;
                    StopProcess(previous);
                    return true;
                }

                return true;
            }

            // Clean up any previously exited process handle before starting a new one.
            ReleaseLocked();

            if (!TryStartCandidate(effectiveReason, out var started))
            {
                return false;
            }

            _activeProcess = started;
            _activeReason = effectiveReason;
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            ReleaseLocked();
        }
    }

    internal IReadOnlyList<InhibitorCommand> BuildCandidates(string reason)
    {
        var catPath = ResolveCatPath();
        if (catPath is null)
        {
            return [];
        }

        var desktop = _desktopEnv ?? Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "";
        var preferGnome = desktop.Contains("GNOME", StringComparison.OrdinalIgnoreCase);
        var preferKde = !preferGnome && desktop.Contains("KDE", StringComparison.OrdinalIgnoreCase);

        var order = preferGnome
            ? new[] { BackendKind.Gnome, BackendKind.Systemd, BackendKind.Kde }
            : preferKde
                ? new[] { BackendKind.Kde, BackendKind.Systemd, BackendKind.Gnome }
                : new[] { BackendKind.Systemd, BackendKind.Gnome, BackendKind.Kde };

        var candidates = new List<InhibitorCommand>(3);
        foreach (var kind in order)
        {
            switch (kind)
            {
                case BackendKind.Gnome:
                    if (FindExecutable("gnome-session-inhibit") is { Length: > 0 } gnomePath)
                    {
                        candidates.Add(new InhibitorCommand(
                            gnomePath,
                            ["--app-id", Who, "--reason", reason, "--inhibit", "suspend", catPath]));
                    }
                    break;

                case BackendKind.Kde:
                    if (FindExecutable("kde-inhibit") is { Length: > 0 } kdePath)
                    {
                        candidates.Add(new InhibitorCommand(
                            kdePath,
                            ["--power", catPath]));
                    }
                    break;

                case BackendKind.Systemd:
                    if (FindExecutable("systemd-inhibit") is { Length: > 0 } systemdPath)
                    {
                        candidates.Add(new InhibitorCommand(
                            systemdPath,
                            ["--what=idle", $"--who={Who}", $"--why={reason}", "--mode=block", catPath]));
                    }
                    break;
            }
        }

        return candidates;
    }

    private string? ResolveCatPath() =>
        FindExecutable("cat");

    private string? FindExecutable(string name)
    {
        var pathVariable = _pathOverride ?? Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVariable))
        {
            pathVariable = FallbackPath;
        }
        var matches = _executables.FindAll(name, pathVariable);
        return matches.Count > 0 ? matches[0] : null;
    }

    private bool TryStartCandidate(string reason, out ILinuxInhibitorProcess? started)
    {
        started = null;
        foreach (var candidate in BuildCandidates(reason))
        {
            var process = _processStarter.TryStart(candidate.Executable, candidate.Arguments);
            if (process is null)
            {
                continue;
            }
            if (process.HasExited)
            {
                StopProcess(process);
                continue;
            }
            started = process;
            return true;
        }

        return false;
    }

    private void ReleaseLocked()
    {
        var process = _activeProcess;
        _activeProcess = null;
        _activeReason = null;
        if (process is not null)
        {
            StopProcess(process);
        }
    }

    private static void StopProcess(ILinuxInhibitorProcess process)
    {
        try
        {
            process.StopAndDispose(GracefulExitTimeoutMs);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or Win32Exception or ObjectDisposedException)
        {
        }
    }

    private enum BackendKind
    {
        Systemd,
        Gnome,
        Kde,
    }

    internal sealed record InhibitorCommand(string Executable, IReadOnlyList<string> Arguments);

    internal interface ILinuxInhibitorProcess
    {
        bool HasExited { get; }
        void StopAndDispose(int gracefulTimeoutMs);
    }

    internal interface ILinuxInhibitorProcessStarter
    {
        ILinuxInhibitorProcess? TryStart(string executable, IReadOnlyList<string> arguments);
    }

    private sealed class SystemLinuxInhibitorProcessStarter : ILinuxInhibitorProcessStarter
    {
        public static SystemLinuxInhibitorProcessStarter Instance { get; } = new();

        public ILinuxInhibitorProcess? TryStart(string executable, IReadOnlyList<string> arguments)
        {
            var psi = new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var arg in arguments)
            {
                psi.ArgumentList.Add(arg);
            }

            try
            {
                var process = Process.Start(psi);
                if (process is null)
                {
                    return null;
                }
                // Drain stdout/stderr asynchronously so an inhibitor that logs warnings cannot block on a full pipe.
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                return new SystemLinuxInhibitorProcess(process);
            }
            catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
            {
                return null;
            }
        }
    }

    private sealed class SystemLinuxInhibitorProcess(Process process) : ILinuxInhibitorProcess
    {
        public bool HasExited
        {
            get
            {
                try
                {
                    return process.HasExited;
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception or ObjectDisposedException)
                {
                    return true;
                }
            }
        }

        public void StopAndDispose(int gracefulTimeoutMs)
        {
            try
            {
                try
                {
                    process.StandardInput.Close();
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException)
                {
                }

                if (!HasExited && !process.WaitForExit(gracefulTimeoutMs))
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(gracefulTimeoutMs);
                    }
                    catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
                    {
                    }
                }
            }
            finally
            {
                process.Dispose();
            }
        }
    }
}
