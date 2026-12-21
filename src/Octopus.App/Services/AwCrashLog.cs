using Octopus.Runtime.Diagnostics;

namespace Octopus.App.Services;

/// <summary>
/// Desktop crash and unhandled-exception logger for the AwAUI host.
/// Delegates file writing, rotation, deduplication, and burst-limiting to <see cref="CrashLogCore"/>.
/// </summary>
public static class AwCrashLog
{
    public static bool HasWrittenTerminatingCrash => CrashLogCore.HasWrittenTerminatingCrash;

    public static string ResolveLogDirectory(string? dataDirOverride = null, string? homeOverride = null) =>
        CrashLogCore.ResolveLogDirectory(dataDirOverride, homeOverride);

    public static bool Install(string? directory = null) =>
        CrashLogCore.Install(directory, out _);

    public static string? WriteCrash(
        string source,
        object? exceptionObject,
        bool isTerminating,
        string? directory = null,
        DateTimeOffset? now = null) =>
        CrashLogCore.WriteCrash(source, exceptionObject, isTerminating, directory, now);

    public static string? WriteUnobserved(
        Exception exception,
        string? directory = null,
        DateTimeOffset? now = null) =>
        CrashLogCore.WriteUnobserved(exception, directory, now);

    public static bool ShouldRecover(Exception exception) =>
        CrashLogCore.ShouldRecover(exception);

    public static string? WriteRecovered(string source, Exception exception, string? directory = null) =>
        CrashLogCore.WriteRecovered(source, exception, directory);

    public static int RunGuardedMainLoop(
        Action<CancellationToken> runLoop,
        CancellationToken cancellationToken,
        string source = "Dispatcher.MainLoop",
        string? directory = null,
        Func<Exception, bool>? shouldRecover = null) =>
        CrashLogCore.RunGuardedMainLoop(runLoop, cancellationToken, source, directory, shouldRecover);

    internal static void ResetDeduplicationForTests() => CrashLogCore.ResetDeduplicationForTests();

    internal static bool TryTakeRecoveredLogSlot(long nowMs, out int suppressed) =>
        CrashLogCore.TryTakeRecoveredLogSlot(nowMs, out suppressed);
}
