using System.Globalization;

namespace Octopus.App.Preview;

/// <summary>Security classification of a URL for the built-in WebView preview.</summary>
public enum PreviewUrlDecisionKind
{
    /// <summary>Allowed to load inside the embedded WebView.</summary>
    Allow,
    /// <summary>Valid external HTTP(S) URL; must open in the system browser instead of the WebView.</summary>
    External,
    /// <summary>User-initiated local <c>file://</c> URI resolved through the contained local preview server.</summary>
    LocalFile,
    /// <summary>Explicitly denied scheme or invalid URL; never loaded in WebView or auto-opened.</summary>
    Deny,
}

/// <summary>Result of evaluating a URL against <see cref="PreviewUrlPolicy"/>.</summary>
public sealed record PreviewUrlDecision(
    PreviewUrlDecisionKind Kind,
    Uri? NormalizedUri,
    string? Reason = null);

/// <summary>
/// Strict default URL security policy for the built-in Web Preview tab (Issue #68).
/// Only loopback HTTP(S) origins (<c>localhost</c>, <c>127.0.0.1</c>, <c>[::1]</c>) and
/// <c>https://*.preview.octoterm.si</c> are allowed inside the embedded WebView.
/// Non-HTTP(S) schemes (<c>file://</c>, <c>javascript:</c>, <c>data:</c>, <c>blob:</c>, etc.) are hard-denied.
/// External HTTP(S) origins are classified as <see cref="PreviewUrlDecisionKind.External"/> so callers delegate
/// them to <see cref="Octopus.Platform.IFileOpener.OpenUrl"/>.
/// </summary>
public static class PreviewUrlPolicy
{
    private const string HostedPreviewSuffix = ".preview.octoterm.si";

    private static readonly string[] HardDeniedSchemes =
    [
        "file",
        "javascript",
        "data",
        "blob",
        "vbscript",
    ];

    /// <summary>
    /// Evaluates a raw URL string strictly (without guessing schemes). Use <see cref="NormalizeUserInput"/> first
    /// when accepting shorthand address-bar inputs like <c>localhost:3000</c>.
    /// </summary>
    public static PreviewUrlDecision Evaluate(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return new PreviewUrlDecision(PreviewUrlDecisionKind.Deny, null, "URL is empty.");
        }

        var trimmed = rawUrl.Trim();
        if (HasExplicitDeniedSchemePrefix(trimmed, out var deniedScheme))
        {
            return new PreviewUrlDecision(
                PreviewUrlDecisionKind.Deny,
                null,
                $"Scheme '{deniedScheme}:' is blocked in Web Preview.");
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return new PreviewUrlDecision(PreviewUrlDecisionKind.Deny, null, "Invalid URL.");
        }

        return Evaluate(uri);
    }

    /// <summary>Evaluates an absolute <see cref="Uri"/> against the strict Web Preview security policy.</summary>
    public static PreviewUrlDecision Evaluate(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
        {
            return new PreviewUrlDecision(PreviewUrlDecisionKind.Deny, null, "URL must be absolute.");
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        if (Array.Exists(HardDeniedSchemes, s => string.Equals(s, scheme, StringComparison.Ordinal)))
        {
            return new PreviewUrlDecision(
                PreviewUrlDecisionKind.Deny,
                null,
                $"Scheme '{scheme}:' is blocked in Web Preview.");
        }

        if (scheme is not ("http" or "https"))
        {
            return new PreviewUrlDecision(
                PreviewUrlDecisionKind.Deny,
                null,
                $"Unsupported scheme '{scheme}:'. Only HTTP and HTTPS are permitted.");
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return new PreviewUrlDecision(PreviewUrlDecisionKind.Deny, null, "URL must include a host.");
        }

        if (IsLoopback(uri) || IsHostedPreviewOrigin(uri))
        {
            return new PreviewUrlDecision(PreviewUrlDecisionKind.Allow, uri);
        }

        return new PreviewUrlDecision(
            PreviewUrlDecisionKind.External,
            uri,
            $"External origin '{uri.Host}' opens in the system browser.");
    }

    /// <summary>
    /// Evaluates user-entered address-bar input for the built-in browser (<see cref="WebPreviewTabViewModel"/>).
    /// Allows any valid <c>http://</c>/<c>https://</c> address (public domains, LAN IPs, localhost) and classifies
    /// explicit <c>file://</c> URIs as <see cref="PreviewUrlDecisionKind.LocalFile"/>. Never used for page-initiated
    /// redirects or Agent auto-preview, which must continue to use <see cref="Evaluate(string?)"/>.
    /// </summary>
    public static PreviewUrlDecision EvaluateUserBrowserInput(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return new PreviewUrlDecision(PreviewUrlDecisionKind.Deny, null, "URL is empty.");
        }

        var trimmed = rawInput.Trim();
        if (trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var fileUri) || !fileUri.IsFile)
            {
                return new PreviewUrlDecision(PreviewUrlDecisionKind.Deny, null, "Invalid file:// URI.");
            }
            return new PreviewUrlDecision(PreviewUrlDecisionKind.LocalFile, fileUri);
        }

        if (HasExplicitDeniedSchemePrefix(trimmed, out var deniedScheme))
        {
            return new PreviewUrlDecision(
                PreviewUrlDecisionKind.Deny,
                null,
                $"Scheme '{deniedScheme}:' is blocked in Web Preview.");
        }

        var normalized = NormalizeBrowserInput(trimmed);
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
        {
            return new PreviewUrlDecision(PreviewUrlDecisionKind.Deny, null, "Invalid URL.");
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https"))
        {
            return new PreviewUrlDecision(
                PreviewUrlDecisionKind.Deny,
                null,
                $"Unsupported scheme '{scheme}:'. Only HTTP, HTTPS, and user-entered file:// URIs are permitted.");
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return new PreviewUrlDecision(PreviewUrlDecisionKind.Deny, null, "URL must include a host.");
        }

        return new PreviewUrlDecision(PreviewUrlDecisionKind.Allow, uri);
    }

    /// <summary>
    /// Validates a user-entered <c>file://</c> URI and verifies the target file exists and is readable.
    /// Rejects non-local UNC hosts and directories with clear failure reasons.
    /// </summary>
    public static bool TryResolveLocalFileUri(Uri fileUri, out string? localPath, out string? errorReason)
    {
        localPath = null;
        errorReason = null;
        if (fileUri is null || !fileUri.IsAbsoluteUri || !fileUri.IsFile)
        {
            errorReason = "Invalid file:// URI.";
            return false;
        }

        if (!string.IsNullOrEmpty(fileUri.Host)
            && !fileUri.IsLoopback
            && !fileUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            errorReason = $"Remote file:// host '{fileUri.Host}' is not supported.";
            return false;
        }

        var candidate = fileUri.LocalPath;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            errorReason = "Invalid local file path.";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            errorReason = ex.Message;
            return false;
        }

        if (Directory.Exists(fullPath))
        {
            errorReason = $"Path is a directory, not a file: {fullPath}";
            return false;
        }

        if (!File.Exists(fullPath))
        {
            errorReason = $"File not found: {fullPath}";
            return false;
        }

        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            errorReason = ex.Message;
            return false;
        }

        localPath = fullPath;
        return true;
    }

    /// <summary>
    /// Normalizes shorthand browser address-bar input (e.g. <c>localhost:5173</c>, <c>192.168.1.10:8080/api</c>,
    /// or <c>docs.example.com/guide</c>) while leaving explicit schemes untouched.
    /// </summary>
    public static string NormalizeBrowserInput(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return string.Empty;
        }

        var trimmed = rawInput.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal) || HasSchemePrefix(trimmed))
        {
            return trimmed;
        }

        var loopbackOrHosted = NormalizeUserInput(trimmed);
        if (!string.Equals(loopbackOrHosted, trimmed, StringComparison.Ordinal))
        {
            return loopbackOrHosted;
        }

        var slashIdx = trimmed.IndexOf('/');
        var authority = slashIdx >= 0 ? trimmed[..slashIdx] : trimmed;
        var colonIdx = authority.LastIndexOf(':');
        var hasNumericPort = colonIdx > 0
            && colonIdx + 1 < authority.Length
            && !authority.Contains(']', StringComparison.Ordinal)
            && int.TryParse(authority[(colonIdx + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out _);
        var hostOnly = hasNumericPort ? authority[..colonIdx] : authority;

        if (hasNumericPort || System.Net.IPAddress.TryParse(hostOnly, out _))
        {
            return "http://" + trimmed;
        }

        if (authority.Contains('.', StringComparison.Ordinal) && !authority.Contains(' ', StringComparison.Ordinal))
        {
            return "https://" + trimmed;
        }

        return trimmed;
    }

    /// <summary>
    /// Normalizes shorthand user input from the address bar (e.g. <c>localhost:5173</c>, <c>127.0.0.1:3000</c>,
    /// <c>[::1]:8080</c>, or <c>demo.preview.octoterm.si</c>) while preserving explicit schemes untouched so
    /// denied schemes like <c>file://</c> or <c>javascript:</c> are never rewritten.
    /// </summary>
    public static string NormalizeUserInput(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return string.Empty;
        }

        var trimmed = rawInput.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal) || HasSchemePrefix(trimmed))
        {
            return trimmed;
        }

        if (trimmed.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("127.0.0.1", StringComparison.Ordinal)
            || trimmed.StartsWith("[::1]", StringComparison.Ordinal))
        {
            return "http://" + trimmed;
        }

        var slashIdx = trimmed.IndexOf('/');
        var hostPart = slashIdx >= 0 ? trimmed[..slashIdx] : trimmed;
        if (hostPart.EndsWith(HostedPreviewSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return "https://" + trimmed;
        }

        return trimmed;
    }

    /// <summary>
    /// True when <paramref name="uri"/> is an HTTP or HTTPS loopback URL on <c>localhost</c>,
    /// <c>127.0.0.1</c>, or <c>[::1]</c>.
    /// </summary>
    public static bool IsLoopback(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
        {
            return false;
        }

        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host;
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("127.0.0.1", StringComparison.Ordinal)
            || host.Equals("::1", StringComparison.Ordinal)
            || host.Equals("[::1]", StringComparison.Ordinal);
    }

    /// <summary>True when <paramref name="rawUrl"/> parses as an HTTP(S) loopback URL.</summary>
    public static bool IsLoopback(string? rawUrl) =>
        !string.IsNullOrWhiteSpace(rawUrl)
        && Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)
        && IsLoopback(uri);

    /// <summary>True when <paramref name="uri"/> is allowed to load inside the embedded WebView.</summary>
    public static bool IsAllowed(Uri? uri) => Evaluate(uri).Kind == PreviewUrlDecisionKind.Allow;

    /// <summary>True when <paramref name="rawUrl"/> is allowed to load inside the embedded WebView.</summary>
    public static bool IsAllowed(string? rawUrl) => Evaluate(rawUrl).Kind == PreviewUrlDecisionKind.Allow;

    /// <summary>True when <paramref name="uri"/> is an HTTPS origin under <c>*.preview.octoterm.si</c>.</summary>
    public static bool IsHostedPreviewOrigin(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
        {
            return false;
        }

        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host;
        if (host.Length <= HostedPreviewSuffix.Length
            || !host.EndsWith(HostedPreviewSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var prefix = host[..^HostedPreviewSuffix.Length];
        if (string.IsNullOrEmpty(prefix) || prefix.StartsWith('.') || prefix.EndsWith('.') || prefix.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Produces a canonical URL string for tab deduplication: lowercase scheme and host, omits default ports,
    /// normalizes empty path to <c>/</c>, and strips fragments.
    /// </summary>
    public static string? NormalizeForDeduplication(string? rawUrl)
    {
        var normalizedInput = NormalizeUserInput(rawUrl);
        if (!Uri.TryCreate(normalizedInput, UriKind.Absolute, out var uri))
        {
            return null;
        }
        return NormalizeForDeduplication(uri);
    }

    /// <summary>Produces a canonical URL string for tab deduplication.</summary>
    public static string NormalizeForDeduplication(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.ToLowerInvariant(),
            Host = uri.Host.ToLowerInvariant(),
            Fragment = string.Empty,
        };
        if (string.IsNullOrEmpty(builder.Path))
        {
            builder.Path = "/";
        }
        if ((builder.Scheme == "http" && builder.Port == 80)
            || (builder.Scheme == "https" && builder.Port == 443))
        {
            builder.Port = -1;
        }
        return builder.Uri.AbsoluteUri;
    }

    /// <summary>True when <paramref name="path"/> ends with <c>.html</c> or <c>.htm</c>.</summary>
    public static bool IsHtmlFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        var ext = Path.GetExtension(path.Trim());
        return ext.Equals(".html", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".htm", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Builds a concise tab title for a preview URL (e.g. <c>localhost:5173</c>).</summary>
    public static string FormatTabTitle(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var host = uri.Host.Contains(':', StringComparison.Ordinal) && !uri.Host.StartsWith('[')
            ? $"[{uri.Host}]"
            : uri.Host;
        var authority = uri.IsDefaultPort
            ? host
            : string.Create(CultureInfo.InvariantCulture, $"{host}:{uri.Port}");
        return authority;
    }

    private static bool HasExplicitDeniedSchemePrefix(string input, out string scheme)
    {
        var colon = input.IndexOf(':');
        if (colon > 0)
        {
            var candidate = input[..colon].ToLowerInvariant();
            if (Array.Exists(HardDeniedSchemes, s => string.Equals(s, candidate, StringComparison.Ordinal)))
            {
                scheme = candidate;
                return true;
            }
        }
        scheme = string.Empty;
        return false;
    }

    private static bool HasSchemePrefix(string input)
    {
        // Distinguish "javascript:alert(1)" / "file:///x" / "data:text/html,..." from "localhost:3000".
        var colon = input.IndexOf(':');
        if (colon <= 0)
        {
            return false;
        }
        var prefix = input[..colon];
        if (prefix.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || prefix.Equals("127.0.0.1", StringComparison.Ordinal)
            || prefix.StartsWith('['))
        {
            return false;
        }
        // RFC 3986 scheme: ALPHA *( ALPHA / DIGIT / "+" / "-" / "." )
        if (!char.IsAsciiLetter(prefix[0]))
        {
            return false;
        }
        for (var i = 1; i < prefix.Length; i++)
        {
            var c = prefix[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '.'))
            {
                return false;
            }
        }
        // If what immediately follows ':' is only digits (optionally followed by '/'), treat it as host:port, not a scheme.
        var afterColon = input[(colon + 1)..];
        if (afterColon.Length > 0 && char.IsAsciiDigit(afterColon[0]))
        {
            var portEnd = afterColon.IndexOf('/');
            var portSlice = portEnd >= 0 ? afterColon[..portEnd] : afterColon;
            if (int.TryParse(portSlice, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                return false;
            }
        }
        return true;
    }
}
