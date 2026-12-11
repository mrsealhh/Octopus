using System.Collections.Concurrent;
using Octopus.Mobile.Diagnostics;

namespace Octopus.Mobile.Hosts;

/// <summary>
/// Privacy-safe behavioral telemetry for the 4-Tab Activity inbox (design: octopus-mobile-inbox-tab-spec.md §8).
/// Emits structured key-value metrics via <see cref="MobileDiagnostics"/> without recording prompts, file paths, or PII.
/// </summary>
public static class MobileActivityTelemetry
{
    private const string Category = "METRIC";
    private static readonly ConcurrentDictionary<string, DateTimeOffset> RecentApprovals = new(StringComparer.Ordinal);
    private static readonly TimeSpan PostApproveOpenWindow = TimeSpan.FromSeconds(10);

    public static void RecordColdStartLandingTab(int tabIndex) =>
        Emit("cold_start_landing_tab", $"tab={TabName(tabIndex)}");

    public static void RecordTabSwitch(int fromTab, int toTab)
    {
        if (fromTab == toTab) return;
        Emit("tab_switch", $"from={TabName(fromTab)} to={TabName(toTab)}");
    }

    public static void RecordInboxCardShown(string cardType, ApprovalRiskLevel? risk, bool isCloud)
    {
        var riskField = risk.HasValue ? risk.Value.ToString().ToLowerInvariant() : "none";
        var hostKind = isCloud ? "cloud" : "local";
        Emit("inbox_card_shown", $"type={Sanitize(cardType)} risk={riskField} host_kind={hostKind}");
    }

    public static void RecordInboxCardResolved(string cardType, string? optionKind, long waitMs, bool fromPush, string? sessionKey = null)
    {
        var kind = string.IsNullOrWhiteSpace(optionKind) ? "unknown" : Sanitize(optionKind);
        var source = fromPush ? "push" : "in_app";
        Emit("inbox_card_resolved", $"type={Sanitize(cardType)} option_kind={kind} wait_ms={Math.Max(0, waitMs)} from={source}");
        if (!string.IsNullOrWhiteSpace(sessionKey) && kind.StartsWith("allow", StringComparison.OrdinalIgnoreCase))
        {
            RecentApprovals[sessionKey] = DateTimeOffset.UtcNow;
        }
    }

    public static void RecordInboxCardStale(string cardType) =>
        Emit("inbox_card_stale", $"type={Sanitize(cardType)}");

    public static void RecordRiskBadgeOpened(string ruleId) =>
        Emit("risk_badge_opened", $"rule_id={Sanitize(ruleId)}");

    public static void NoteSessionOpened(string sessionKey, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(sessionKey)) return;
        if (!RecentApprovals.TryRemove(sessionKey, out var approvedAt)) return;
        var elapsed = (now ?? DateTimeOffset.UtcNow) - approvedAt;
        if (elapsed >= TimeSpan.Zero && elapsed <= PostApproveOpenWindow)
        {
            Emit("approve_then_open_session_within_10s", $"delta_ms={(long)elapsed.TotalMilliseconds}");
        }
    }

    internal static void ClearRecentApprovalsForTests() => RecentApprovals.Clear();

    private static void Emit(string eventName, string fields) =>
        MobileDiagnostics.Info(Category, $"{eventName} {fields}");

    private static string TabName(int tabIndex) => tabIndex switch
    {
        HostsViewModel.TabActivity => "activity",
        HostsViewModel.TabBots => "bots",
        HostsViewModel.TabHosts => "devices",
        HostsViewModel.TabAccount => "me",
        _ => "unknown",
    };

    private static string Sanitize(string value)
    {
        var clean = value.Trim().ToLowerInvariant();
        return clean.Length > 48 ? clean[..48] : clean;
    }
}
