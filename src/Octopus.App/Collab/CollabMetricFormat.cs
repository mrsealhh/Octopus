using System.Globalization;
using Octopus.App.Localization;
using TKCode.Arc;

namespace Octopus.App.Collab;

/// <summary>Compact human-readable formatters shared across convergence and collab diagnostics UIs.</summary>
public static class CollabMetricFormat
{
    public static string FormatTokens(long totalTokens)
    {
        if (totalTokens <= 0) return "";
        if (totalTokens >= 1_000_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{totalTokens / 1_000_000.0:0.##}M tok");
        }
        if (totalTokens >= 1_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{totalTokens / 1_000.0:0.#}k tok");
        }
        return string.Create(CultureInfo.InvariantCulture, $"{totalTokens} tok");
    }

    public static string FormatCost(double? costAmount, string? currency = null)
    {
        if (costAmount is not { } amount || amount < 0 || double.IsNaN(amount) || double.IsInfinity(amount))
        {
            return "";
        }
        var prefix = string.IsNullOrWhiteSpace(currency) || string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase)
            ? "$"
            : $"{currency.Trim()} ";
        return amount >= 0.1
            ? string.Create(CultureInfo.InvariantCulture, $"{prefix}{amount:0.00}")
            : string.Create(CultureInfo.InvariantCulture, $"{prefix}{amount:0.000}");
    }

    public static string FormatDuration(TimeSpan? duration)
    {
        if (duration is not { } d || d <= TimeSpan.Zero) return "";
        if (d.TotalSeconds < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, (int)Math.Round(d.TotalSeconds))}s");
        }
        if (d.TotalMinutes < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalMinutes}m {d.Seconds:00}s");
        }
        return string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalHours}h {d.Minutes:00}m");
    }

    public static string FormatSummaryLine(
        long totalTokens,
        double? costAmount,
        string? costCurrency,
        TimeSpan? duration,
        int toolCalls = 0)
    {
        var parts = new List<string>(4);
        if (FormatTokens(totalTokens) is { Length: > 0 } tok) parts.Add(tok);
        if (FormatCost(costAmount, costCurrency) is { Length: > 0 } cost) parts.Add(cost);
        if (FormatDuration(duration) is { Length: > 0 } dur) parts.Add(dur);
        if (toolCalls > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.WorktreeConvergenceToolsFormat, toolCalls));
        return string.Join(" · ", parts);
    }

    public static string TaskStatusLabel(CollabTaskStatus status) => status switch
    {
        CollabTaskStatus.Queued => AppLangResources.Get(AppLangResourceKind.WorktreeConvergenceTaskStatusQueued),
        CollabTaskStatus.Running => AppLangResources.Get(AppLangResourceKind.WorktreeConvergenceTaskStatusRunning),
        CollabTaskStatus.WaitingApproval => AppLangResources.Get(AppLangResourceKind.WorktreeConvergenceTaskStatusWaiting),
        CollabTaskStatus.Completed => AppLangResources.Get(AppLangResourceKind.WorktreeConvergenceTaskStatusCompleted),
        CollabTaskStatus.Failed => AppLangResources.Get(AppLangResourceKind.WorktreeConvergenceTaskStatusFailed),
        CollabTaskStatus.Cancelled => AppLangResources.Get(AppLangResourceKind.WorktreeConvergenceTaskStatusCancelled),
        _ => status.ToString(),
    };

    public static BadgeTone TaskStatusTone(CollabTaskStatus status) => status switch
    {
        CollabTaskStatus.Completed => BadgeTone.Success,
        CollabTaskStatus.Failed => BadgeTone.Danger,
        CollabTaskStatus.WaitingApproval => BadgeTone.Warning,
        CollabTaskStatus.Running => BadgeTone.Info,
        _ => BadgeTone.Neutral,
    };
}
