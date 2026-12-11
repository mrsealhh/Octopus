using System.Text.RegularExpressions;
using Octopus.Mobile.Localization;

namespace Octopus.Mobile.Hosts;

/// <summary>Client-side heuristic risk level for an ACP pending approval (design: octopus-mobile-inbox-tab-spec.md §4).</summary>
public enum ApprovalRiskLevel
{
    Low = 0,
    Medium = 1,
    High = 2,
}

/// <summary>Deterministic risk assessment result with rule ID for telemetry and localized explanation.</summary>
public readonly record struct ApprovalRiskAssessment(
    ApprovalRiskLevel Level,
    string RuleId,
    MobileLangResourceKind ReasonResource)
{
    public bool IsHigh => Level == ApprovalRiskLevel.High;
    public bool IsMedium => Level == ApprovalRiskLevel.Medium;
    public bool IsLow => Level == ApprovalRiskLevel.Low;
    public bool ShouldHideAllowAlways => Level == ApprovalRiskLevel.High;

    public string BadgeText => MobileLangResources.Get(Level switch
    {
        ApprovalRiskLevel.High => MobileLangResourceKind.InboxRiskHigh,
        ApprovalRiskLevel.Medium => MobileLangResourceKind.InboxRiskMedium,
        _ => MobileLangResourceKind.InboxRiskLow,
    });

    public string ReasonText => MobileLangResources.Get(ReasonResource);
}

/// <summary>
/// Pure, NativeAOT-safe risk heuristic classifier for Phase 1 approval cards (octopus-mobile-inbox-tab-spec.md §4).
/// Philosophy: prefer false positives over false negatives; high risk hides <c>allow_always</c>.
/// </summary>
public static partial class ApprovalRiskClassifier
{
    private static readonly string[] DefaultBranchNames = ["main", "master", "trunk", "default"];

    public static ApprovalRiskAssessment Classify(
        string? title,
        string? detail,
        string? warning,
        bool isCloud,
        string? branchName,
        string? defaultBranchName = null,
        string? kind = "permission")
    {
        if (!string.IsNullOrWhiteSpace(warning))
        {
            return new(ApprovalRiskLevel.High, "host_warning", MobileLangResourceKind.InboxRiskReasonHostWarning);
        }

        var combined = $"{title}\n{detail}";

        if (DestructiveRmRegex().IsMatch(combined))
        {
            return new(ApprovalRiskLevel.High, "destructive_rm", MobileLangResourceKind.InboxRiskReasonDestructiveRm);
        }

        if (GitForcePushRegex().IsMatch(combined))
        {
            return new(ApprovalRiskLevel.High, "git_force_push", MobileLangResourceKind.InboxRiskReasonGitForcePush);
        }

        if (DestructiveSqlRegex().IsMatch(combined))
        {
            return new(ApprovalRiskLevel.High, "destructive_sql", MobileLangResourceKind.InboxRiskReasonDestructiveSql);
        }

        if (SudoRegex().IsMatch(combined))
        {
            return new(ApprovalRiskLevel.High, "privileged_sudo", MobileLangResourceKind.InboxRiskReasonPrivilegedSudo);
        }

        if (RecursiveChmodRegex().IsMatch(combined))
        {
            return new(ApprovalRiskLevel.High, "recursive_chmod", MobileLangResourceKind.InboxRiskReasonRecursiveChmod);
        }

        if (RemotePipeShellRegex().IsMatch(combined))
        {
            return new(ApprovalRiskLevel.High, "remote_pipe_shell", MobileLangResourceKind.InboxRiskReasonRemotePipeShell);
        }

        if (SecretPathRegex().IsMatch(combined))
        {
            return new(ApprovalRiskLevel.High, "secret_path", MobileLangResourceKind.InboxRiskReasonSecretPath);
        }

        if (IsReadOnlyCommand(detail, title))
        {
            return new(ApprovalRiskLevel.Low, "readonly_command", MobileLangResourceKind.InboxRiskReasonReadonly);
        }

        var isDefaultBranch = IsOnDefaultBranch(branchName, defaultBranchName);
        var isPlan = string.Equals(kind, "plan", StringComparison.OrdinalIgnoreCase);

        if (!isCloud && isDefaultBranch && !isPlan && IsLikelyWriteAction(combined))
        {
            return new(ApprovalRiskLevel.High, "local_default_branch_write", MobileLangResourceKind.InboxRiskReasonLocalDefaultBranchWrite);
        }

        if (isCloud && !isDefaultBranch)
        {
            return new(ApprovalRiskLevel.Low, "cloud_isolated_branch", MobileLangResourceKind.InboxRiskReasonCloudIsolated);
        }

        return new(ApprovalRiskLevel.Medium, "standard_write", MobileLangResourceKind.InboxRiskReasonStandardWrite);
    }

    /// <summary>
    /// Combines an optional server-supplied risk tier (Phase 2 D3) with the client heuristic:
    /// upgrades if the server reports a higher risk; never downgrades a client High-risk match.
    /// </summary>
    public static ApprovalRiskAssessment CombineWithProtocolRisk(ApprovalRiskAssessment heuristic, string? protocolRisk)
    {
        if (!TryParseProtocolRisk(protocolRisk, out var serverLevel)) return heuristic;
        if (serverLevel > heuristic.Level)
        {
            return new(serverLevel, "protocol_risk", MobileLangResourceKind.InboxRiskReasonProtocol);
        }
        if (serverLevel == ApprovalRiskLevel.Low && heuristic.RuleId == "standard_write")
        {
            return new(ApprovalRiskLevel.Low, "protocol_risk", MobileLangResourceKind.InboxRiskReasonProtocol);
        }
        return heuristic;
    }

    public static bool TryParseProtocolRisk(string? raw, out ApprovalRiskLevel level)
    {
        level = ApprovalRiskLevel.Medium;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        switch (raw.Trim().ToLowerInvariant())
        {
            case "high":
            case "critical":
                level = ApprovalRiskLevel.High;
                return true;
            case "medium":
            case "moderate":
                level = ApprovalRiskLevel.Medium;
                return true;
            case "low":
                level = ApprovalRiskLevel.Low;
                return true;
            default:
                return false;
        }
    }

    public static bool IsOnDefaultBranch(string? branchName, string? defaultBranchName = null)
    {
        var branch = NormalizeBranch(branchName);
        if (string.IsNullOrEmpty(branch)) return true;

        var def = NormalizeBranch(defaultBranchName);
        if (!string.IsNullOrEmpty(def) && string.Equals(branch, def, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return DefaultBranchNames.Any(n => string.Equals(branch, n, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeBranch(string? branch)
    {
        if (string.IsNullOrWhiteSpace(branch)) return "";
        var trimmed = branch.Trim();
        const string refsHeads = "refs/heads/";
        if (trimmed.StartsWith(refsHeads, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[refsHeads.Length..];
        }
        return trimmed;
    }

    private static bool IsReadOnlyCommand(string? detail, string? title)
    {
        var candidate = !string.IsNullOrWhiteSpace(detail) ? detail.Trim() : title?.Trim() ?? "";
        if (string.IsNullOrEmpty(candidate)) return false;

        // Reject shell redirection, command chaining, or destructive flags inside read-only commands.
        if (candidate.Contains('>', StringComparison.Ordinal)
            || candidate.Contains("&&", StringComparison.Ordinal)
            || candidate.Contains(';', StringComparison.Ordinal)
            || candidate.Contains("-delete", StringComparison.OrdinalIgnoreCase)
            || candidate.Contains("-exec", StringComparison.OrdinalIgnoreCase)
            || candidate.Contains("| tee", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ReadOnlyCommandRegex().IsMatch(candidate);
    }

    private static bool IsLikelyWriteAction(string combined)
    {
        if (SafeTestCommandRegex().IsMatch(combined) && !WriteMutationRegex().IsMatch(combined))
        {
            return false;
        }
        return true;
    }

    [GeneratedRegex(@"\brm\s+(-[a-zA-Z]*[rR][a-zA-Z]*f|-[a-zA-Z]*f[a-zA-Z]*[rR]|-r\s+-f|-f\s+-r|--recursive\s+--force|--force\s+--recursive)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DestructiveRmRegex();

    [GeneratedRegex(@"\bgit\s+push\b[^\r\n]*(\s--force\b|\s-f\b|\s--force-with-lease\b)", RegexOptions.IgnoreCase)]
    private static partial Regex GitForcePushRegex();

    [GeneratedRegex(@"\b(drop\s+(table|database|schema|index|view)|truncate\s+(table\s+)?[a-zA-Z0-9_`""]+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DestructiveSqlRegex();

    [GeneratedRegex(@"(^|[\s;|&(])sudo(\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex SudoRegex();

    [GeneratedRegex(@"\b(chmod|chown)\s+(-[a-zA-Z]*[rR]|--recursive)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RecursiveChmodRegex();

    [GeneratedRegex(@"\b(curl|wget)\b[^\r\n]*\|\s*(sudo\s+)?(sh|bash|zsh)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RemotePipeShellRegex();

    [GeneratedRegex(@"(^|[\s/\\""'=(])(\.env(\.[a-zA-Z0-9_-]+)?|id_rsa|id_ed25519|credentials\.json|secrets?\.(json|ya?ml|toml)|[^/\s\\]+\.(pem|key))($|[\s/\\""',;:])", RegexOptions.IgnoreCase)]
    private static partial Regex SecretPathRegex();

    [GeneratedRegex(@"^(ls|cat|head|tail|pwd|wc|tree|grep|rg|find|which|whoami|uname|git\s+(status|diff|log|show|rev-parse|branch(\s+(-a|--list|--show-current))?))(\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ReadOnlyCommandRegex();

    [GeneratedRegex(@"\b(dotnet\s+test|pytest|npm\s+test|pnpm\s+test|yarn\s+test|cargo\s+test|go\s+test)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SafeTestCommandRegex();

    [GeneratedRegex(@"(>|>>|\b(write|edit|patch|delete|remove|migrate|install|push|commit|reset|rebase|merge|mv|cp|mkdir|touch|sed\s+-i)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex WriteMutationRegex();
}
