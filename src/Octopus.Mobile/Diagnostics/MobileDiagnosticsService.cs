using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Octopus.Mobile.Common;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Diagnostics;

/// <summary>Single sanitized diagnostic breadcrumb recorded in the in-memory ring buffer.</summary>
public sealed record MobileDiagnosticLogEntry(
    DateTimeOffset Timestamp,
    string Level,
    string Category,
    string Message)
{
    public string FormatLine() => string.Create(
        CultureInfo.InvariantCulture,
        $"{Timestamp.ToUniversalTime():HH:mm:ss.fff} [{Level}] [{Category}] {Message}");
}

/// <summary>Sanitized connection and latency summary for a single paired or known remote host.</summary>
public sealed record DiagnosticHostEntry(
    string HostId,
    string Name,
    HostLink Link,
    bool IsPaired,
    bool IsOnline,
    int ProjectCount,
    int SessionCount,
    int? LatencyMs);

/// <summary>Structured runtime diagnostics snapshot safe to display, copy, or export.</summary>
public sealed record MobileDiagnosticsSnapshot(
    DateTimeOffset CapturedAtUtc,
    string AppVersion,
    string Platform,
    string RuntimeDescription,
    bool IsSignedIn,
    bool IsLocalOnly,
    string AccountDisplayName,
    string? AccountEmail,
    string? RelayServerUrl,
    IReadOnlyList<DiagnosticHostEntry> Hosts,
    int ActiveSessionCount,
    int WorkingSessionCount,
    int WaitingSessionCount,
    int PendingApprovalCount,
    int PendingOutboxCount,
    IReadOnlyList<MobileDiagnosticLogEntry> RecentLogs,
    IReadOnlyList<string> CrashLogSummaries);

/// <summary>Outcome of exporting a sanitized diagnostics report to disk.</summary>
public sealed record MobileDiagnosticsExportResult(
    string FilePath,
    string FileName,
    long SizeBytes,
    string ReportText);

/// <summary>
/// Compile-time regex secret redaction pipeline applied to every log line, crash excerpt,
/// notification banner, and exported diagnostics report so tokens, passwords, and private keys
/// can never leak.
/// </summary>
public static partial class MobileDiagnosticsRedactor
{
    private const string Redacted = "[REDACTED]";

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.CultureInvariant)]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(@"(?i)\b((?:Bearer|Token)\s+)[A-Za-z0-9\-._~+/=]{6,}", RegexOptions.CultureInvariant)]
    private static partial Regex AuthHeaderTokenRegex();

    [GeneratedRegex(@"(?i)(Ocp-Apim-Subscription-Key\s*[:=]\s*)([^\s""',;&\r\n\}]{4,})", RegexOptions.CultureInvariant)]
    private static partial Regex AzureSubscriptionKeyRegex();

    [GeneratedRegex(@"(?i)([""']?(?:access[_-]?token|refresh[_-]?token|id[_-]?token|session[_-]?token|token|api[_-]?key|apikey|access[_-]?key|client[_-]?secret|password|passwd|secret|private[_-]?key|authorization|cookie|set-cookie)[""']?\s*[:=]\s*[""']?)(?!Bearer\b|Token\b|\[REDACTED\])([^\s""',;&\r\n\}]{3,})", RegexOptions.CultureInvariant)]
    private static partial Regex SecretKeyValueRegex();

    [GeneratedRegex(@"\b(?:sk-(?:proj-|ant-)?[A-Za-z0-9_-]{12,}|gh[pousr]_[A-Za-z0-9]{16,}|octo_pat_[A-Za-z0-9_-]{10,}|eyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{6,})\b", RegexOptions.CultureInvariant)]
    private static partial Regex KnownTokenPrefixRegex();

    [GeneratedRegex(@"(?i)\boctopus://(pair|relay|(?:bot|provider|plugin)(?:/[a-z0-9_-]+)?)[?#][^\s""'<>]+", RegexOptions.CultureInvariant)]
    private static partial Regex OctopusDeepLinkRegex();

    [GeneratedRegex(@"(?i)([?&](?:token|access_token|refresh_token|secret|key|api_key|code|password|sig|signature)=)[^&\s""'<>]+", RegexOptions.CultureInvariant)]
    private static partial Regex UrlSecretQueryRegex();

    [GeneratedRegex(@"\b([A-Za-z0-9._%+-])([A-Za-z0-9._%+-]*)(@[A-Za-z0-9.-]+\.[A-Za-z]{2,})\b", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(/(?:Users|home)/)[^/\s""':;,\r\n]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnixUserPathRegex();

    [GeneratedRegex(@"(?i)([A-Z]:\\Users\\)[^\\\s""':;,\r\n]+", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsUserPathRegex();

    /// <summary>Redacts tokens, API keys, passwords, PEM private keys, deep-link payloads, emails, and user home directories.</summary>
    public static string RedactSecrets(string? input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;

        var text = input;
        text = PemPrivateKeyRegex().Replace(text, "[REDACTED_PRIVATE_KEY]");
        text = AuthHeaderTokenRegex().Replace(text, "$1" + Redacted);
        text = AzureSubscriptionKeyRegex().Replace(text, "$1" + Redacted);
        text = SecretKeyValueRegex().Replace(text, "$1" + Redacted);
        text = KnownTokenPrefixRegex().Replace(text, Redacted);
        text = OctopusDeepLinkRegex().Replace(text, "octopus://$1?" + Redacted);
        text = UrlSecretQueryRegex().Replace(text, "$1" + Redacted);
        text = EmailRegex().Replace(text, "$1***$3");
        text = UnixUserPathRegex().Replace(text, "$1<user>");
        text = WindowsUserPathRegex().Replace(text, "$1<user>");
        return text;
    }

    /// <summary>Sanitizes a server URL by stripping userinfo, query parameters, and fragments.</summary>
    public static string? SanitizeServerUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        if (Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            var builder = new UriBuilder(uri.Scheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port, uri.AbsolutePath);
            return builder.Uri.AbsoluteUri.TrimEnd('/');
        }
        return RedactSecrets(rawUrl.Trim());
    }
}

/// <summary>
/// Runtime diagnostics collector, bounded in-memory log ring buffer, crash log summarizer,
/// and sanitized report exporter for Octopus Mobile.
/// </summary>
public sealed class MobileDiagnosticsService
{
    public const int DefaultLogCapacity = 200;

    private readonly Lock _gate = new();
    private readonly MobileDiagnosticLogEntry[] _ring;
    private readonly TimeProvider _timeProvider;
    private int _head;
    private int _count;

    public MobileDiagnosticsService(int capacity = DefaultLogCapacity, TimeProvider? timeProvider = null)
    {
        _ring = new MobileDiagnosticLogEntry[Math.Max(16, capacity)];
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Optional latency probe invoked per online host during snapshot collection.</summary>
    public Func<RemoteHost, CancellationToken, Task<int?>>? LatencyProbe { get; set; }

    /// <summary>Optional outbox count override; when null, counts entries in <c>quick-dispatch-outbox.json</c>.</summary>
    public Func<int>? PendingOutboxCountProvider { get; set; }

    public event Action? Changed;

    public static string AppVersion { get; } =
        typeof(MobileDiagnosticsService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(MobileDiagnosticsService).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    public void Info(string category, string message) => Log("INFO", category, message);

    public void Warn(string category, string message) => Log("WARN", category, message);

    public void Error(string category, string message, Exception? exception = null)
    {
        var detail = exception is null
            ? message
            : $"{message} ({exception.GetType().Name}: {exception.Message})";
        Log("ERROR", category, detail);
    }

    public void Log(string level, string category, string message)
    {
        var safeLevel = string.IsNullOrWhiteSpace(level) ? "INFO" : level.Trim().ToUpperInvariant();
        var safeCategory = string.IsNullOrWhiteSpace(category) ? "APP" : category.Trim().ToUpperInvariant();
        var safeMessage = MobileDiagnosticsRedactor.RedactSecrets(message);
        if (safeMessage.Length > 1000)
        {
            safeMessage = safeMessage[..1000] + "…";
        }

        var entry = new MobileDiagnosticLogEntry(_timeProvider.GetUtcNow(), safeLevel, safeCategory, safeMessage);
        lock (_gate)
        {
            _ring[_head] = entry;
            _head = (_head + 1) % _ring.Length;
            if (_count < _ring.Length)
            {
                _count++;
            }
        }
        Changed?.Invoke();
    }

    public IReadOnlyList<MobileDiagnosticLogEntry> GetRecentLogs(int maxCount = 100)
    {
        lock (_gate)
        {
            if (_count == 0) return [];
            var take = Math.Min(_count, Math.Max(1, maxCount));
            var result = new MobileDiagnosticLogEntry[take];
            var start = (_head - take + _ring.Length) % _ring.Length;
            for (var i = 0; i < take; i++)
            {
                result[i] = _ring[(start + i) % _ring.Length];
            }
            return result;
        }
    }

    public void ClearLogs()
    {
        lock (_gate)
        {
            Array.Clear(_ring);
            _head = 0;
            _count = 0;
        }
        Changed?.Invoke();
    }

    public async Task<MobileDiagnosticsSnapshot> CollectSnapshotAsync(
        IRemoteWorkspace? workspace = null,
        IAccountSession? account = null,
        string? dataDirectory = null,
        CancellationToken cancellationToken = default)
    {
        var ws = workspace ?? MobileHost.Workspace;
        var acct = account ?? MobileHost.Account;
        var resolvedDir = !string.IsNullOrWhiteSpace(dataDirectory)
            ? dataDirectory
            : MobilePreferences.Current.DataDirectory;

        var hostEntries = new List<DiagnosticHostEntry>();
        var activeSessions = 0;
        var workingSessions = 0;
        var waitingSessions = 0;

        foreach (var host in ws.Hosts.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sessions = host.Projects.SelectMany(static p => p.Sessions).ToArray();
            activeSessions += sessions.Length;
            workingSessions += sessions.Count(static s => s.Activity == SessionActivity.Working);
            waitingSessions += sessions.Count(static s => s.Activity == SessionActivity.Waiting);

            int? latencyMs = null;
            if (host.IsOnline && LatencyProbe is { } probe)
            {
                try
                {
                    latencyMs = await probe(host, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
                {
                    latencyMs = null;
                }
            }

            hostEntries.Add(new DiagnosticHostEntry(
                HostId: host.Id,
                Name: MobileDiagnosticsRedactor.RedactSecrets(host.Name),
                Link: host.Link,
                IsPaired: host.IsPaired,
                IsOnline: host.IsOnline,
                ProjectCount: host.Projects.Count,
                SessionCount: sessions.Length,
                LatencyMs: latencyMs));
        }

        var outboxCount = PendingOutboxCountProvider is not null
            ? Math.Max(0, PendingOutboxCountProvider())
            : ReadPendingOutboxCount(resolvedDir);

        var crashSummaries = CollectCrashLogSummaries(resolvedDir);
        var platformDescription = $"{RuntimeInformation.OSDescription.Trim()} ({RuntimeInformation.ProcessArchitecture})";

        return new MobileDiagnosticsSnapshot(
            CapturedAtUtc: _timeProvider.GetUtcNow(),
            AppVersion: AppVersion,
            Platform: platformDescription,
            RuntimeDescription: RuntimeInformation.FrameworkDescription,
            IsSignedIn: acct.IsSignedIn,
            IsLocalOnly: acct.IsLocalOnly,
            AccountDisplayName: MobileDiagnosticsRedactor.RedactSecrets(acct.DisplayName),
            AccountEmail: string.IsNullOrWhiteSpace(acct.Email) ? null : MobileDiagnosticsRedactor.RedactSecrets(acct.Email),
            RelayServerUrl: MobileDiagnosticsRedactor.SanitizeServerUrl(acct.Server),
            Hosts: hostEntries,
            ActiveSessionCount: activeSessions,
            WorkingSessionCount: workingSessions,
            WaitingSessionCount: waitingSessions,
            PendingApprovalCount: ws.PendingApprovals.Count,
            PendingOutboxCount: outboxCount,
            RecentLogs: GetRecentLogs(120),
            CrashLogSummaries: crashSummaries);
    }

    public string FormatReport(MobileDiagnosticsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var sb = new StringBuilder();
        sb.AppendLine("# Octopus Mobile Diagnostics Report");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"CapturedAtUtc: {snapshot.CapturedAtUtc:O}"));
        sb.AppendLine($"AppVersion: {snapshot.AppVersion}");
        sb.AppendLine($"Platform: {snapshot.Platform}");
        sb.AppendLine($"Runtime: {snapshot.RuntimeDescription}");
        sb.AppendLine();

        sb.AppendLine("## Account & Relay");
        sb.AppendLine($"Mode: {(snapshot.IsSignedIn ? "SignedIn" : snapshot.IsLocalOnly ? "LocalOnly" : "SignedOut")}");
        sb.AppendLine($"DisplayName: {snapshot.AccountDisplayName}");
        if (!string.IsNullOrWhiteSpace(snapshot.AccountEmail))
        {
            sb.AppendLine($"Email: {snapshot.AccountEmail}");
        }
        sb.AppendLine($"RelayServer: {snapshot.RelayServerUrl ?? "(none)"}");
        sb.AppendLine();

        sb.AppendLine("## Activity & Queue");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"ActiveSessions: {snapshot.ActiveSessionCount} (working={snapshot.WorkingSessionCount}, waiting={snapshot.WaitingSessionCount})"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"PendingApprovals: {snapshot.PendingApprovalCount}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"PendingOutbox: {snapshot.PendingOutboxCount}"));
        sb.AppendLine();

        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"## Hosts ({snapshot.Hosts.Count})"));
        if (snapshot.Hosts.Count == 0)
        {
            sb.AppendLine("(none)");
        }
        else
        {
            foreach (var host in snapshot.Hosts)
            {
                var latency = host.LatencyMs is { } ms ? string.Create(CultureInfo.InvariantCulture, $"{ms}ms") : "n/a";
                sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"- {host.Name} [{host.HostId}] | link={host.Link} | paired={host.IsPaired} | online={host.IsOnline} | projects={host.ProjectCount} | sessions={host.SessionCount} | latency={latency}"));
            }
        }
        sb.AppendLine();

        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"## Crash Logs ({snapshot.CrashLogSummaries.Count})"));
        if (snapshot.CrashLogSummaries.Count == 0)
        {
            sb.AppendLine("(none)");
        }
        else
        {
            foreach (var crash in snapshot.CrashLogSummaries)
            {
                sb.AppendLine($"- {crash}");
            }
        }
        sb.AppendLine();

        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"## Recent Logs ({snapshot.RecentLogs.Count})"));
        if (snapshot.RecentLogs.Count == 0)
        {
            sb.AppendLine("(empty)");
        }
        else
        {
            foreach (var log in snapshot.RecentLogs)
            {
                sb.AppendLine(log.FormatLine());
            }
        }

        // Fail-safe final redaction pass across the entire formatted report.
        return MobileDiagnosticsRedactor.RedactSecrets(sb.ToString());
    }

    public async Task<MobileDiagnosticsExportResult> ExportReportAsync(
        MobileDiagnosticsSnapshot snapshot,
        string? targetDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var reportText = FormatReport(snapshot);
        var exportDir = ResolveExportDirectory(targetDirectory);
        Directory.CreateDirectory(exportDir);

        var stamp = snapshot.CapturedAtUtc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var fileName = $"octopus-mobile-diag-{stamp}.txt";
        var filePath = Path.Combine(exportDir, fileName);

        var bytes = Encoding.UTF8.GetBytes(reportText);
        await File.WriteAllBytesAsync(filePath, bytes, cancellationToken).ConfigureAwait(false);
        return new MobileDiagnosticsExportResult(filePath, fileName, bytes.Length, reportText);
    }

    private static string ResolveExportDirectory(string? targetDirectory)
    {
        if (!string.IsNullOrWhiteSpace(targetDirectory))
        {
            return targetDirectory;
        }
        if (MobilePreferences.Current.DataDirectory is { Length: > 0 } dataDir)
        {
            return Path.Combine(dataDir, "diagnostics");
        }
        return Path.Combine(Path.GetTempPath(), "octopus-mobile-diagnostics");
    }

    private static int ReadPendingOutboxCount(string? dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) return 0;
        var outboxPath = Path.Combine(dataDirectory, MainTabsPage.OutboxFileName);
        if (!File.Exists(outboxPath)) return 0;

        try
        {
            var json = File.ReadAllText(outboxPath, Encoding.UTF8);
            var records = JsonSerializer.Deserialize(json, QuickDispatchOutboxJsonContext.Default.ListQuickDispatchOutboxRecord);
            return records?.Count ?? 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return 0;
        }
    }

    private static IReadOnlyList<string> CollectCrashLogSummaries(string? dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || !Directory.Exists(dataDirectory))
        {
            return [];
        }

        var candidateDirs = new[]
        {
            dataDirectory,
            Path.Combine(dataDirectory, "diagnostics"),
            Path.Combine(dataDirectory, "logs"),
        };

        var files = new List<string>();
        foreach (var dir in candidateDirs)
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                files.AddRange(Directory.GetFiles(dir, "crash-*.log"));
                files.AddRange(Directory.GetFiles(dir, "native-exit-*.log"));
                var unobserved = Path.Combine(dir, "unobserved.log");
                if (File.Exists(unobserved))
                {
                    files.Add(unobserved);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        var summaries = new List<string>();
        foreach (var file in files.Distinct(StringComparer.Ordinal).OrderByDescending(File.GetLastWriteTimeUtc).Take(10))
        {
            try
            {
                var fileName = Path.GetFileName(file);
                var firstLine = File.ReadLines(file, Encoding.UTF8)
                    .FirstOrDefault(static line => !string.IsNullOrWhiteSpace(line))
                    ?? "(empty)";
                var clean = MobileDiagnosticsRedactor.RedactSecrets(firstLine.Trim());
                if (clean.Length > 160)
                {
                    clean = clean[..160] + "…";
                }
                summaries.Add($"{fileName}: {clean}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return summaries;
    }
}
