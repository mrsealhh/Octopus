using System.Globalization;
using Octopus.Core.Agents;
using Octopus.Storage;

namespace Octopus.App.Collab;

/// <summary>Result of evaluating a collaboration guardrail or auto-approval rule.</summary>
public sealed record AwCollabPolicyDecision(
    bool Allowed,
    string Reason,
    bool AutoApprove = false);

/// <summary>Immutable point-in-time summary of the active collaboration policy.</summary>
public sealed record AwCollabPolicySummary(
    bool Enabled,
    CollabIsolationMode IsolationMode,
    int MaxDelegationDepth,
    int MaxConcurrentFanOut,
    int DefaultMaxHops,
    bool AutoWakeupCaller,
    bool AutoApproveReadOnly,
    bool AllowRemoteHosts,
    string PillLabel);

/// <summary>
/// Evaluates collaboration guardrails, auto-approval rules, concurrency limits, and workspace isolation settings
/// for the desktop collaboration runtime, producing a compact policy summary pill for diagnostics UI.
/// </summary>
public sealed class AwCollabPolicy
{
    public const int DefaultMaxConcurrentFanOut = 4;
    public const int MinConcurrentFanOut = 1;
    public const int MaxAllowedConcurrentFanOut = 16;
    public const int MinDelegationDepth = 0;
    public const int MaxAllowedDelegationDepth = 6;
    public const int DefaultMaxReplyChars = 3500;

    private static readonly string[] ReadOnlyToolHints =
    [
        "read",
        "list",
        "search",
        "grep",
        "glob",
        "inspect",
        "status",
        "diff",
        "log",
        "view",
    ];

    private readonly ISettingsStore? _settings;
    private readonly CollabSettings _fallbackSettings;
    private int _maxConcurrentFanOut;
    private bool _autoApproveReadOnly;

    public AwCollabPolicy(
        ISettingsStore? settings = null,
        int maxConcurrentFanOut = DefaultMaxConcurrentFanOut,
        bool autoApproveReadOnly = false)
    {
        _settings = settings;
        _fallbackSettings = new CollabSettings();
        _maxConcurrentFanOut = ClampFanOutLimit(maxConcurrentFanOut);
        _autoApproveReadOnly = autoApproveReadOnly;
    }

    private CollabSettings CurrentSettings => _settings?.Current.Agents.Collab ?? _fallbackSettings;

    public bool Enabled => CurrentSettings.Enabled;

    public CollabIsolationMode IsolationMode => CurrentSettings.DefaultIsolation;

    public int MaxDelegationDepth => Math.Clamp(
        CurrentSettings.MaxDelegationDepth,
        MinDelegationDepth,
        MaxAllowedDelegationDepth);

    public int DefaultMaxHops => Math.Clamp(
        CurrentSettings.MaxNegotiationHops,
        CollabSettings.MinNegotiationHops,
        CollabSettings.MaxAllowedNegotiationHops);

    public int MaxConcurrentFanOut
    {
        get => _maxConcurrentFanOut;
        set => _maxConcurrentFanOut = ClampFanOutLimit(value);
    }

    public bool WakeCallerOnReply => CurrentSettings.AutoWakeupCaller;

    public bool AllowRemoteHosts => CurrentSettings.AllowRemoteHosts;

    public bool AutoApproveReadOnly
    {
        get => _autoApproveReadOnly;
        set => _autoApproveReadOnly = value;
    }

    public bool CancelDelegationsWhenStopped => true;

    public int MaxReplyChars => DefaultMaxReplyChars;

    /// <summary>Compact human-readable pill summarizing the active collaboration policy.</summary>
    public string PillLabel => BuildPillLabel(
        Enabled,
        IsolationMode,
        MaxDelegationDepth,
        MaxConcurrentFanOut,
        AutoApproveReadOnly);

    public bool AllowsRemoteIsolation(CollabIsolationMode mode) =>
        AllowRemoteHosts && mode == CollabIsolationMode.Shared;

    /// <summary>Evaluates whether a delegation at <paramref name="currentDepth"/> satisfies policy guardrails.</summary>
    public AwCollabPolicyDecision EvaluateDelegation(
        int currentDepth,
        bool isRemote = false,
        CollabIsolationMode? requestedIsolation = null,
        bool isBotDelegation = false)
    {
        if (!Enabled)
        {
            return new AwCollabPolicyDecision(false, "Collaboration is disabled by policy.");
        }

        if (currentDepth < 0)
        {
            return new AwCollabPolicyDecision(false, "Delegation depth cannot be negative.");
        }

        var maxDepth = MaxDelegationDepth;
        if (currentDepth >= maxDepth)
        {
            return new AwCollabPolicyDecision(
                false,
                string.Create(CultureInfo.InvariantCulture, $"Delegation depth {currentDepth} reaches max depth {maxDepth}."));
        }

        var effectiveIsolation = requestedIsolation ?? IsolationMode;
        if (isRemote)
        {
            if (!AllowRemoteHosts)
            {
                return new AwCollabPolicyDecision(false, "Remote host delegations are disabled by policy.");
            }

            if (!AllowsRemoteIsolation(effectiveIsolation))
            {
                return new AwCollabPolicyDecision(
                    false,
                    $"Remote delegations only allow Shared isolation (requested {effectiveIsolation}).");
            }
        }

        if (isBotDelegation && effectiveIsolation != CollabIsolationMode.Shared)
        {
            return new AwCollabPolicyDecision(
                false,
                $"Bot delegations require Shared isolation (requested {effectiveIsolation}).");
        }

        var autoApprove = AutoApproveReadOnly && effectiveIsolation == CollabIsolationMode.ReadOnly;
        return new AwCollabPolicyDecision(
            Allowed: true,
            Reason: autoApprove
                ? "Allowed and auto-approved under ReadOnly isolation policy."
                : $"Allowed under {effectiveIsolation} isolation.",
            AutoApprove: autoApprove);
    }

    /// <summary>Evaluates whether launching <paramref name="requestedTaskCount"/> fan-out workers fits concurrency limits.</summary>
    public AwCollabPolicyDecision EvaluateFanOut(int requestedTaskCount, int activeTaskCount = 0)
    {
        if (!Enabled)
        {
            return new AwCollabPolicyDecision(false, "Collaboration is disabled by policy.");
        }

        if (requestedTaskCount <= 0)
        {
            return new AwCollabPolicyDecision(false, "Fan-out requires at least one target worker.");
        }

        var normalizedActive = Math.Max(0, activeTaskCount);
        var projected = normalizedActive + requestedTaskCount;
        var limit = MaxConcurrentFanOut;
        if (projected > limit)
        {
            return new AwCollabPolicyDecision(
                false,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Fan-out of {requestedTaskCount} (projected {projected}) exceeds concurrency limit {limit}."));
        }

        return new AwCollabPolicyDecision(
            Allowed: true,
            Reason: string.Create(
                CultureInfo.InvariantCulture,
                $"Allowed ({projected}/{limit} concurrent fan-out slots)."));
    }

    /// <summary>Evaluates whether an approval request can be auto-approved under current policy.</summary>
    public AwCollabPolicyDecision EvaluateAutoApproval(
        string? toolOrAction,
        CollabIsolationMode? isolation = null,
        bool isReadOnlyAction = false)
    {
        if (!Enabled)
        {
            return new AwCollabPolicyDecision(false, "Collaboration is disabled by policy.");
        }

        var effectiveIsolation = isolation ?? IsolationMode;
        var isReadOnly = isReadOnlyAction
            || effectiveIsolation == CollabIsolationMode.ReadOnly
            || IsReadOnlyToolName(toolOrAction);

        if (AutoApproveReadOnly && isReadOnly)
        {
            return new AwCollabPolicyDecision(
                Allowed: true,
                Reason: "Auto-approved read-only collaboration action.",
                AutoApprove: true);
        }

        return new AwCollabPolicyDecision(
            Allowed: true,
            Reason: "Requires explicit user approval.",
            AutoApprove: false);
    }

    /// <summary>Builds an immutable policy snapshot suitable for diagnostics and ledger export.</summary>
    public AwCollabPolicySummary BuildSummary()
    {
        var enabled = Enabled;
        var isolation = IsolationMode;
        var maxDepth = MaxDelegationDepth;
        var maxFanOut = MaxConcurrentFanOut;
        var maxHops = DefaultMaxHops;
        var autoWakeup = WakeCallerOnReply;
        var autoApproveRo = AutoApproveReadOnly;
        var allowRemote = AllowRemoteHosts;
        var pill = BuildPillLabel(enabled, isolation, maxDepth, maxFanOut, autoApproveRo);

        return new AwCollabPolicySummary(
            Enabled: enabled,
            IsolationMode: isolation,
            MaxDelegationDepth: maxDepth,
            MaxConcurrentFanOut: maxFanOut,
            DefaultMaxHops: maxHops,
            AutoWakeupCaller: autoWakeup,
            AutoApproveReadOnly: autoApproveRo,
            AllowRemoteHosts: allowRemote,
            PillLabel: pill);
    }

    private static int ClampFanOutLimit(int limit) =>
        Math.Clamp(limit, MinConcurrentFanOut, MaxAllowedConcurrentFanOut);

    private static string BuildPillLabel(
        bool enabled,
        CollabIsolationMode isolation,
        int maxDepth,
        int maxFanOut,
        bool autoApproveReadOnly)
    {
        if (!enabled)
        {
            return "Policy: Disabled";
        }

        var isolationText = isolation switch
        {
            CollabIsolationMode.Worktree => "Worktree",
            CollabIsolationMode.ReadOnly => "ReadOnly",
            _ => "Shared",
        };

        var suffix = autoApproveReadOnly ? " · Auto-RO" : string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{isolationText} · D{maxDepth} · ≤{maxFanOut}{suffix}");
    }

    private static bool IsReadOnlyToolName(string? toolOrAction)
    {
        if (string.IsNullOrWhiteSpace(toolOrAction))
        {
            return false;
        }

        var trimmed = toolOrAction.Trim();
        foreach (var hint in ReadOnlyToolHints)
        {
            if (trimmed.StartsWith(hint, StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("_" + hint, StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("-" + hint, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
