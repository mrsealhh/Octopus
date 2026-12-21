
namespace Octopus.App.Preview;

public enum AwPreviewUrlDecisionKind
{
    AllowHttp,
    AllowLocalFile,
    Deny,
}

public sealed record AwPreviewUrlDecision(
    AwPreviewUrlDecisionKind Kind,
    Uri? NormalizedUri = null,
    string? LocalFilePath = null,
    string? Reason = null);

/// <summary>
/// URL policy for <see cref="AwWebPreviewTabView"/> supporting active HTTP(S) and local <c>file://</c>
/// browsing (#387) while rejecting unsafe schemes (<c>javascript:</c>, <c>data:</c>, <c>vbscript:</c>).
/// </summary>
public static class AwPreviewUrlPolicy
{
    public static string NormalizeInput(string? raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        if (trimmed.Contains("://", StringComparison.Ordinal) || trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (Path.IsPathRooted(trimmed) && File.Exists(trimmed))
        {
            return new Uri(Path.GetFullPath(trimmed)).AbsoluteUri;
        }

        // Preserve explicit dangerous schemes like javascript:alert(1) or data:text/html so Evaluate denies them.
        var colon = trimmed.IndexOf(':');
        if (colon > 0)
        {
            var beforeColon = trimmed[..colon];
            var afterColon = trimmed[(colon + 1)..];
            var looksLikeHostPort = !beforeColon.Contains('/')
                && afterColon.Length > 0
                && char.IsDigit(afterColon[0]);
            if (!looksLikeHostPort)
            {
                return trimmed;
            }
        }

        var isLoopback = trimmed.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("127.0.0.1", StringComparison.Ordinal)
            || trimmed.StartsWith("[::1]", StringComparison.Ordinal);
        return (isLoopback ? "http://" : "https://") + trimmed;
    }

    public static AwPreviewUrlDecision Evaluate(string? rawInput)
    {
        var normalized = NormalizeInput(rawInput);
        if (normalized.Length == 0)
        {
            return new AwPreviewUrlDecision(AwPreviewUrlDecisionKind.Deny, Reason: "URL is empty.");
        }

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
        {
            return new AwPreviewUrlDecision(AwPreviewUrlDecisionKind.Deny, Reason: $"Invalid URL: {rawInput}");
        }

        if (uri.Scheme is "http" or "https")
        {
            return new AwPreviewUrlDecision(AwPreviewUrlDecisionKind.AllowHttp, NormalizedUri: uri);
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
        {
            var localPath = uri.LocalPath;
            if (string.IsNullOrWhiteSpace(localPath))
            {
                return new AwPreviewUrlDecision(AwPreviewUrlDecisionKind.Deny, Reason: "Invalid local file URI.");
            }

            return new AwPreviewUrlDecision(
                AwPreviewUrlDecisionKind.AllowLocalFile,
                NormalizedUri: uri,
                LocalFilePath: Path.GetFullPath(localPath));
        }

        return new AwPreviewUrlDecision(
            AwPreviewUrlDecisionKind.Deny,
            Reason: $"Blocked unsupported URI scheme \"{uri.Scheme}:\". Only http://, https://, and file:// are allowed.");
    }
}
