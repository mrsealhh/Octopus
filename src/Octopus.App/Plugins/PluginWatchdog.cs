using Octopus.Plugins.Catalog;
using Octopus.Plugins.Runtime;
using TKCode.Arc;

namespace Octopus.App.Plugins;

/// <summary>Health grade assigned by the plugin performance watchdog.</summary>
public enum PluginHealthGrade
{
    Inactive,
    Healthy,
    Warning,
    Critical,
}

/// <summary>Point-in-time diagnostic metrics for one plugin.</summary>
public sealed record PluginDiagnosticSnapshot(
    string Id,
    string Name,
    string Version,
    PluginHostState HostState,
    bool IsEnabled,
    PluginHealthGrade Health,
    string? HealthReason,
    long Turns,
    double AverageTurnMs,
    double LongestTurnMs,
    long MailboxDepth,
    long CoalescedDropped,
    int ActiveTimers,
    bool IsBackgroundThrottled,
    long TrackedBytes,
    int SubscriptionCount,
    int OverlayCount,
    bool IsOverlayPaused,
    bool IsOverlayAutoPaused,
    int TimelineSlotCount,
    DateTimeOffset? ActivatedAt,
    string? LastError);

/// <summary>Aggregated summary across all installed/running plugins for the Watchdog Panel header.</summary>
public sealed record PluginWatchdogSummary(
    int RunningCount,
    int TotalEnabledCount,
    int WarningOrCriticalCount,
    long TotalTurns,
    int TotalActiveTimers,
    long TotalCoalescedDropped,
    long TotalTrackedBytes,
    int TotalOverlays,
    double LastOverlayFrameMs,
    double PeakOverlayFrameMs,
    long OverlayBudgetOverruns,
    bool HasAutoPausedOverlays);

/// <summary>
/// Evaluates runtime and rendering metrics across all plugins and classifies health anomalies
/// (slow JS turns, mailbox backpressure, timer leaks, memory growth, overlay frame budget overruns).
/// </summary>
public static class PluginWatchdog
{
    public const double WarnLongestTurnMs = 250.0;
    public const double CriticalLongestTurnMs = 800.0;
    public const double WarnAverageTurnMs = 50.0;
    public const long WarnMailboxDepth = 100;
    public const long CriticalMailboxDepth = 1000;
    public const int WarnActiveTimers = 50;
    public const int CriticalActiveTimers = 300;
    public const long WarnTrackedBytes = 32L * 1024 * 1024;

    public static (PluginHealthGrade Grade, string? Reason) EvaluateHealth(
        PluginHostState state,
        bool isEnabled,
        PluginRuntimeStats? stats,
        int activeTimers,
        bool overlayAutoPaused,
        string? lastError)
    {
        if (!isEnabled)
        {
            return (PluginHealthGrade.Inactive, null);
        }

        if (state is PluginHostState.Failed or PluginHostState.Stopped or PluginHostState.Crashed)
        {
            return (PluginHealthGrade.Critical, lastError ?? PluginText.Get("插件运行时异常或已停止", "Plugin runtime faulted or stopped"));
        }

        if (state == PluginHostState.Inactive)
        {
            return (PluginHealthGrade.Inactive, null);
        }

        var longestMs = stats?.LongestTurnMs ?? 0;
        var avgMs = stats?.AverageTurnMs ?? 0;
        var mailbox = stats?.Mailbox ?? 0;
        var bytes = stats?.TrackedBytes ?? 0;

        if (overlayAutoPaused)
        {
            return (PluginHealthGrade.Critical, PluginText.Get("覆盖层渲染连续超出 8ms 预算，已自动暂停", "Overlay rendering repeatedly exceeded 8ms budget and was auto-paused"));
        }
        if (mailbox >= CriticalMailboxDepth)
        {
            return (PluginHealthGrade.Critical, PluginText.Get($"消息队列积压 {mailbox} 条（阈值 {CriticalMailboxDepth}）", $"Mailbox backpressure: {mailbox} queued (threshold {CriticalMailboxDepth})"));
        }
        if (longestMs >= CriticalLongestTurnMs)
        {
            return (PluginHealthGrade.Critical, PluginText.Get($"最长单轮执行 {longestMs:F0} ms（阈值 {CriticalLongestTurnMs:F0} ms）", $"Peak turn {longestMs:F0} ms (threshold {CriticalLongestTurnMs:F0} ms)"));
        }
        if (activeTimers >= CriticalActiveTimers)
        {
            return (PluginHealthGrade.Critical, PluginText.Get($"活跃定时器过多：{activeTimers} 个", $"Excessive active timers: {activeTimers}"));
        }

        if (longestMs >= WarnLongestTurnMs)
        {
            return (PluginHealthGrade.Warning, PluginText.Get($"单轮峰值耗时偏高（{longestMs:F0} ms）", $"High peak turn latency ({longestMs:F0} ms)"));
        }
        if (avgMs >= WarnAverageTurnMs)
        {
            return (PluginHealthGrade.Warning, PluginText.Get($"平均单轮耗时偏高（{avgMs:F1} ms）", $"High average turn latency ({avgMs:F1} ms)"));
        }
        if (mailbox >= WarnMailboxDepth)
        {
            return (PluginHealthGrade.Warning, PluginText.Get($"消息队列存在积压（{mailbox}）", $"Mailbox queue depth elevated ({mailbox})"));
        }
        if (activeTimers >= WarnActiveTimers)
        {
            return (PluginHealthGrade.Warning, PluginText.Get($"活跃定时器较多（{activeTimers}）", $"Elevated active timers ({activeTimers})"));
        }
        if (bytes >= WarnTrackedBytes)
        {
            return (PluginHealthGrade.Warning, PluginText.Get($"引擎累计分配内存偏高（{FormatBytes(bytes)}）", $"High JS tracked allocation ({FormatBytes(bytes)})"));
        }

        return (PluginHealthGrade.Healthy, null);
    }

    public static (PluginWatchdogSummary Summary, IReadOnlyList<PluginDiagnosticSnapshot> Items) Capture(
        IPluginCatalog catalog,
        PluginManager manager,
        PluginOverlays? overlays = null,
        PluginTimelineService? timeline = null)
    {
        var activeOverlays = overlays ?? PluginOverlays.Current;
        var activeTimeline = timeline ?? PluginTimelineService.Current;
        var language = PluginText.Language;

        var packages = catalog.Packages
            .Where(p => p.Status != PluginStatus.Shadowed)
            .ToList();

        List<PluginDiagnosticSnapshot> items = [with(capacity: packages.Count)];
        var runningCount = 0;
        var enabledCount = 0;
        var alertCount = 0;
        long totalTurns = 0;
        var totalTimers = 0;
        long totalCoalesced = 0;
        long totalBytes = 0;
        var totalOverlays = 0;

        foreach (var pkg in packages)
        {
            var host = manager.Find(pkg.Id);
            var isEnabled = pkg.Status == PluginStatus.Enabled;
            if (isEnabled) enabledCount++;

            var state = host?.State ?? PluginHostState.Inactive;
            if (state == PluginHostState.Running) runningCount++;

            var stats = host?.Stats;
            var activeTimers = host?.ActiveTimerCount ?? 0;
            var overlayCount = activeOverlays?.CountForPlugin(pkg.Id) ?? 0;
            var overlayPaused = activeOverlays?.IsPluginPaused(pkg.Id) ?? false;
            var overlayAutoPaused = activeOverlays?.IsPluginAutoPaused(pkg.Id) ?? false;
            var timelineSlots = activeTimeline?.CountForPlugin(pkg.Id) ?? 0;

            var (grade, reason) = EvaluateHealth(state, isEnabled, stats, activeTimers, overlayAutoPaused, host?.LastError);
            if (grade is PluginHealthGrade.Warning or PluginHealthGrade.Critical) alertCount++;

            var turns = stats?.Turns ?? 0;
            var coalesced = stats?.CoalescedDropped ?? 0;
            var bytes = stats?.TrackedBytes ?? 0;
            totalTurns += turns;
            totalTimers += activeTimers;
            totalCoalesced += coalesced;
            totalBytes += bytes;
            totalOverlays += overlayCount;

            var name = pkg.Manifest is { } m
                ? m.Localized.Pick(language, "name") ?? m.Name
                : pkg.Id;
            var version = pkg.Manifest?.Version is { } v ? $"v{v}" : "";

            items.Add(new PluginDiagnosticSnapshot(
                pkg.Id,
                name,
                version,
                state,
                isEnabled,
                grade,
                reason,
                turns,
                stats?.AverageTurnMs ?? 0,
                stats?.LongestTurnMs ?? 0,
                stats?.Mailbox ?? 0,
                coalesced,
                activeTimers,
                host?.IsBackgroundThrottled ?? false,
                bytes,
                host?.SubscriptionCount ?? 0,
                overlayCount,
                overlayPaused,
                overlayAutoPaused,
                timelineSlots,
                host?.ActivatedAt,
                host?.LastError));
        }

        // Surface Critical / Warning plugins first, then Running by peak latency, then Inactive.
        items.Sort((a, b) =>
        {
            var rankA = SortRank(a.Health);
            var rankB = SortRank(b.Health);
            var c = rankA.CompareTo(rankB);
            if (c != 0) return c;
            c = b.LongestTurnMs.CompareTo(a.LongestTurnMs);
            if (c != 0) return c;
            return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        });

        var summary = new PluginWatchdogSummary(
            runningCount,
            enabledCount,
            alertCount,
            totalTurns,
            totalTimers,
            totalCoalesced,
            totalBytes,
            totalOverlays,
            activeOverlays?.LastFrameMs ?? 0,
            activeOverlays?.PeakFrameMs ?? 0,
            activeOverlays?.BudgetOverruns ?? 0,
            activeOverlays?.HasAutoPausedPlugins ?? false);

        return (summary, items);
    }

    private static int SortRank(PluginHealthGrade grade) => grade switch
    {
        PluginHealthGrade.Critical => 0,
        PluginHealthGrade.Warning => 1,
        PluginHealthGrade.Healthy => 2,
        _ => 3,
    };

    public static BadgeTone ToneOf(PluginHealthGrade grade) => grade switch
    {
        PluginHealthGrade.Critical => BadgeTone.Danger,
        PluginHealthGrade.Warning => BadgeTone.Warning,
        PluginHealthGrade.Healthy => BadgeTone.Success,
        _ => BadgeTone.Neutral,
    };

    public static string LabelOf(PluginHealthGrade grade) => grade switch
    {
        PluginHealthGrade.Critical => PluginText.Get("告警", "Critical"),
        PluginHealthGrade.Warning => PluginText.Get("偏高", "Warning"),
        PluginHealthGrade.Healthy => PluginText.Get("健康", "Healthy"),
        _ => PluginText.Get("待命", "Idle"),
    };

    public static string FormatBytes(long bytes) => bytes switch
    {
        <= 0 => "0 B",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GB",
    };

    public static string FormatDuration(double ms) => ms switch
    {
        <= 0.005 => "0 ms",
        < 1.0 => $"{ms:F2} ms",
        < 100.0 => $"{ms:F1} ms",
        _ => $"{ms:F0} ms",
    };
}
