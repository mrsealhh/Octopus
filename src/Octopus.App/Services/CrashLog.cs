using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Threading;
using Octopus.Runtime.Diagnostics;

namespace Octopus.App.Services;

/// <summary>
/// Desktop crash logger: delegates pure crash/unobserved-task logging to <see cref="CrashLogCore"/> and adds
/// Avalonia UI-thread exception recovery (including layout-manager unsticking) and Windows native crash hooks.
/// </summary>
public static class CrashLog
{
    private static int s_dispatcherAttached;

    internal static bool HasWrittenTerminatingCrash => CrashLogCore.HasWrittenTerminatingCrash;

    public static string ResolveLogDirectory(string? dataDirOverride = null, string? homeOverride = null) =>
        CrashLogCore.ResolveLogDirectory(dataDirOverride, homeOverride);

    public static void Install(string? directory = null)
    {
        if (!CrashLogCore.Install(directory, out var resolvedDirectory)) return;

        if (directory is null && OperatingSystem.IsWindows())
        {
            var nativeStatus = WindowsNativeCrashLog.Install(resolvedDirectory, StartupTrace.Path, CrashLogCore.AppVersion);
            if (!string.IsNullOrEmpty(nativeStatus))
            {
                StartupTrace.Log("crashlog:windows-native", nativeStatus);
            }
        }
    }

    public static void AttachDispatcher()
    {
        if (Interlocked.Exchange(ref s_dispatcherAttached, 1) != 0) return;
        Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;
    }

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

    internal static void ResetDeduplicationForTests() => CrashLogCore.ResetDeduplicationForTests();

    public static bool ShouldRecover(Exception exception) => CrashLogCore.ShouldRecover(exception);

    public static string? WriteRecovered(string source, Exception exception, string? directory = null) =>
        CrashLogCore.WriteRecovered(source, exception, directory);

    public static int RunGuardedMainLoop(
        Action<CancellationToken> runLoop,
        CancellationToken cancellationToken,
        string source = "Dispatcher.MainLoop",
        string? directory = null,
        Func<Exception, bool>? shouldRecover = null) =>
        CrashLogCore.RunGuardedMainLoop(runLoop, cancellationToken, source, directory, shouldRecover);

    internal static bool TryTakeRecoveredLogSlot(long nowMs, out int suppressed) =>
        CrashLogCore.TryTakeRecoveredLogSlot(nowMs, out suppressed);

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (e.Handled)
        {
            WriteCrash("Dispatcher.UIThread", e.Exception, isTerminating: false);
            return;
        }
        if (!ShouldRecover(e.Exception))
        {
            WriteCrash("Dispatcher.UIThread", e.Exception, isTerminating: true);
            return;
        }

        e.Handled = true;
        RecoverStuckLayoutManagers(e.Exception);
        if (TryTakeRecoveredLogSlot(Environment.TickCount64, out var suppressed))
        {
            var source = suppressed > 0
                ? $"Dispatcher.UIThread (recovered; {suppressed} more suppressed before this)"
                : "Dispatcher.UIThread (recovered)";
            WriteCrash(source, e.Exception, isTerminating: false);
            StartupTrace.LogException("dispatcher:recovered", e.Exception);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_LayoutManager")]
    private static extern ILayoutManager GetTopLevelLayoutManager(TopLevel topLevel);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_queued")]
    private static extern ref bool LayoutManagerQueued(
        [UnsafeAccessorType("Avalonia.Layout.LayoutManager, Avalonia.Base")] object manager);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_running")]
    private static extern ref bool LayoutManagerRunning(
        [UnsafeAccessorType("Avalonia.Layout.LayoutManager, Avalonia.Base")] object manager);

    internal static void RecoverStuckLayoutManagers(Exception exception)
    {
        var stack = exception.StackTrace;
        if (string.IsNullOrEmpty(stack)
            || (!stack.Contains("LayoutManager.ExecuteLayoutPass", StringComparison.Ordinal)
                && !stack.Contains("LayoutManager.ExecuteMeasurePass", StringComparison.Ordinal)
                && !stack.Contains("LayoutManager.ExecuteArrangePass", StringComparison.Ordinal)))
        {
            return;
        }
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }
        foreach (var window in desktop.Windows)
        {
            TryUnstickLayoutManager(window);
        }
    }

    internal static bool TryUnstickLayoutManager(TopLevel? topLevel)
    {
        if (topLevel is null)
        {
            return false;
        }
        try
        {
            return TryUnstickLayoutManager(GetTopLevelLayoutManager(topLevel));
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryUnstickLayoutManager(ILayoutManager? manager)
    {
        if (manager is null || !string.Equals(manager.GetType().FullName, "Avalonia.Layout.LayoutManager", StringComparison.Ordinal))
        {
            return false;
        }
        try
        {
            if (!LayoutManagerQueued(manager) || LayoutManagerRunning(manager))
            {
                return false;
            }
            LayoutManagerQueued(manager) = false;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
