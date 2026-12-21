using System.Diagnostics;
using System.Text;
using Octopus.Platform;

namespace Octopus.App.Services;

/// <summary>
/// Prevents launching two Octopus desktop instances against the same data directory.
/// Holds an OS-level exclusive file lock (<c>&lt;DataDirectory&gt;/.lock</c>) for the lifetime of the primary process,
/// automatically released by the kernel on normal exit or crash. Secondary launches forward any <c>octopus://</c>
/// URI or an activation ping to the running instance and exit immediately.
/// </summary>
public sealed class AwSingleInstanceGuard : IDisposable
{
    public const string LockFileName = ".lock";
    public const string AllowMultiInstanceArg = "--allow-multi-instance";
    public const string DesktopRole = "desktop";

    private static readonly TimeSpan DefaultRetryDuration = TimeSpan.FromMilliseconds(2000);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(50);

    private FileStream? _stream;

    private AwSingleInstanceGuard(FileStream stream, string lockFilePath)
    {
        _stream = stream;
        LockFilePath = lockFilePath;
    }

    public string LockFilePath { get; }

    /// <summary>
    /// Returns true when the single-instance lock should be bypassed (custom <c>OCTOPUS_DATA_DIR</c>
    /// or <c>--allow-multi-instance</c>) so isolated dev/test instances never conflict with a running desktop app.
    /// </summary>
    public static bool ShouldBypass(string[]? args, string? dataDirOverride = null)
    {
        var isolated = dataDirOverride ?? Environment.GetEnvironmentVariable(FixedAppPaths.Variable);
        if (!string.IsNullOrWhiteSpace(isolated))
        {
            return true;
        }

        if (args is null || args.Length == 0)
        {
            return false;
        }

        foreach (var arg in args)
        {
            if (string.Equals(arg, AllowMultiInstanceArg, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves the active data directory (<c>OCTOPUS_DATA_DIR</c> when set, otherwise <c>&lt;home&gt;/.octopus</c>).
    /// </summary>
    public static string ResolveDataDirectory(string? dataDirOverride = null, string? homeOverride = null)
    {
        var isolated = dataDirOverride ?? Environment.GetEnvironmentVariable(FixedAppPaths.Variable);
        if (!string.IsNullOrWhiteSpace(isolated))
        {
            return Path.GetFullPath(isolated);
        }

        return ResolveDefaultDataDirectory(homeOverride);
    }

    /// <summary>Resolves the default per-user data directory (<c>&lt;home&gt;/.octopus</c>).</summary>
    public static string ResolveDefaultDataDirectory(string? homeOverride = null)
    {
        var home = ResolveHome(homeOverride);
        return Path.GetFullPath(Path.Combine(home, ".octopus"));
    }

    /// <summary>
    /// Attempts to claim single-instance ownership for the resolved data directory.
    /// Returns <c>true</c> when this process is the primary instance (with <paramref name="guard"/> to keep alive
    /// until process exit, or <c>null</c> if locking failed open due to an inaccessible path).
    /// Returns <c>false</c> when another instance is already running, after forwarding any <c>octopus://</c> URI or
    /// window activation signal to it.
    /// </summary>
    public static bool TryAcquireOrForward(
        string[] args,
        out AwSingleInstanceGuard? guard,
        string? dataDirOverride = null,
        string? homeOverride = null,
        string? pipeNameOverride = null,
        TimeSpan? retryDuration = null)
    {
        var dataDir = ResolveDataDirectory(dataDirOverride, homeOverride);
        var lockPath = Path.Combine(dataDir, LockFileName);
        var pipeName = pipeNameOverride ?? AwProtocolActivation.ResolvePipeName(dataDirOverride, homeOverride);
        var uri = AwProtocolActivation.TryParseProtocolUri(args);

        var attempt = TryAcquireLock(lockPath);
        if (attempt.Outcome == LockOutcome.Acquired)
        {
            guard = attempt.Guard;
            return true;
        }

        if (attempt.Outcome == LockOutcome.Unavailable)
        {
            guard = null;
            return true;
        }

        if (TryNotifyRunningInstance(uri, pipeName, timeoutMs: 400))
        {
            guard = null;
            return false;
        }

        // Another instance is either still booting up (pipe not listening yet) or shutting down (about to release lock).
        var budget = retryDuration ?? DefaultRetryDuration;
        if (budget > TimeSpan.Zero)
        {
            var deadline = Stopwatch.GetTimestamp() + (long)(budget.TotalSeconds * Stopwatch.Frequency);
            while (Stopwatch.GetTimestamp() < deadline)
            {
                Thread.Sleep(RetryInterval);

                attempt = TryAcquireLock(lockPath);
                if (attempt.Outcome == LockOutcome.Acquired)
                {
                    guard = attempt.Guard;
                    return true;
                }

                if (attempt.Outcome == LockOutcome.Unavailable)
                {
                    guard = null;
                    return true;
                }

                if (TryNotifyRunningInstance(uri, pipeName, timeoutMs: 150))
                {
                    guard = null;
                    return false;
                }
            }
        }

        guard = null;
        return false;
    }

    public void Dispose()
    {
        // Release the OS file lock by closing the handle; intentionally leave .lock in place to avoid Unix flock unlink races.
        var stream = Interlocked.Exchange(ref _stream, null);
        if (stream is null)
        {
            return;
        }

        try
        {
            var infoPath = LockFilePath + ".info";
            if (File.Exists(infoPath))
            {
                File.Delete(infoPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        stream.Dispose();
    }

    private static bool TryNotifyRunningInstance(Uri? uri, string pipeName, int timeoutMs)
    {
        if (uri is not null && AwProtocolActivation.TryForwardToRunningInstance(uri, pipeName, timeoutMs))
        {
            return true;
        }

        if (uri is null && AwProtocolActivation.TryActivateRunningInstance(pipeName, timeoutMs))
        {
            return true;
        }

        return false;
    }

    private static LockAttempt TryAcquireLock(string lockPath)
    {
        try
        {
            var directory = Path.GetDirectoryName(lockPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                stream.SetLength(0);
                var pidBytes = Encoding.UTF8.GetBytes($"pid={Environment.ProcessId}\nrole={DesktopRole}\n");
                stream.Write(pidBytes, 0, pidBytes.Length);
                stream.Flush();
                try
                {
                    File.WriteAllBytes(lockPath + ".info", pidBytes);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }

                return new LockAttempt(LockOutcome.Acquired, new AwSingleInstanceGuard(stream, lockPath));
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
            or DirectoryNotFoundException
            or PathTooLongException
            or NotSupportedException
            or ArgumentException)
        {
            return new LockAttempt(LockOutcome.Unavailable, null);
        }
        catch (IOException)
        {
            return new LockAttempt(LockOutcome.LockedByOther, null);
        }
    }

    private static string ResolveHome(string? homeOverride)
    {
        if (!string.IsNullOrWhiteSpace(homeOverride))
        {
            return homeOverride;
        }

        if (OperatingSystem.IsWindows())
        {
            var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
            return !string.IsNullOrWhiteSpace(userProfile)
                ? userProfile
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        return Environment.GetEnvironmentVariable("HOME")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private enum LockOutcome
    {
        Acquired,
        LockedByOther,
        Unavailable,
    }

    private readonly record struct LockAttempt(LockOutcome Outcome, AwSingleInstanceGuard? Guard);
}
