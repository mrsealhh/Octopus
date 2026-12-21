using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Octopus.Remote.Host;

public sealed record HostAuditEvent(
    string EventId,
    string? ActorAccountId,
    string? ActorDisplayName,
    string? ApproverAccountId,
    string? SessionId,
    string? ProjectName,
    string? AgentId,
    string? Model,
    string EventType,
    string Severity,
    string Outcome,
    string Summary,
    string DetailsJson,
    DateTimeOffset OccurredAt);

/// <summary>
/// M3 Host execution-plane audit collector (<c>design/team/06</c> §3):
/// redacts secrets before leaving the host, persists to a bounded local JSONL spool for offline resilience,
/// and flushes batches to <c>POST /v1/internal/team-host/audit-batch</c> authenticated with host credentials.
/// </summary>
public sealed partial class HostAuditCollector : IDisposable
{
    public const int MaxSpoolBytes = 10 * 1024 * 1024;
    private const int BatchSize = 100;

    private readonly Uri? _serverBaseUrl;
    private readonly string _hostDeviceId;
    private readonly string? _hostCredential;
    private readonly string? _spoolPath;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Lock _gate = new();
    private readonly List<HostAuditEvent> _memoryQueue = [];
    private readonly Timer? _flushTimer;
    private int _flushing;
    private bool _disposed;

    public HostAuditCollector(
        Uri? serverBaseUrl,
        string hostDeviceId,
        string? hostCredential,
        string? spoolPath = null,
        HttpClient? httpClient = null,
        bool enableBackgroundTimer = true)
    {
        _serverBaseUrl = serverBaseUrl;
        _hostDeviceId = hostDeviceId;
        _hostCredential = hostCredential;
        _spoolPath = spoolPath;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _ownsHttp = httpClient is null;

        LoadSpoolBestEffort();

        if (enableBackgroundTimer && _serverBaseUrl is not null && !string.IsNullOrWhiteSpace(_hostCredential))
        {
            _flushTimer = new Timer(static s => _ = ((HostAuditCollector)s!).FlushAsync(), this, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        }
    }

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _memoryQueue.Count;
            }
        }
    }

    public void Record(
        TeamConnectionPrincipal? principal,
        string eventType,
        string severity,
        string summary,
        string outcome = "ok",
        string? sessionId = null,
        string? projectName = null,
        string? agentId = null,
        string? model = null,
        string? approverAccountId = null,
        string detailsJson = "{}")
    {
        if (_disposed)
        {
            return;
        }

        var redactedSummary = Redact(summary);
        if (redactedSummary.Length > 1024)
        {
            redactedSummary = redactedSummary[..1024];
        }

        var ev = new HostAuditEvent(
            EventId: "hev_" + Guid.NewGuid().ToString("N")[..16],
            ActorAccountId: principal?.AccountId,
            ActorDisplayName: principal?.DisplayName,
            ApproverAccountId: approverAccountId,
            SessionId: sessionId,
            ProjectName: projectName,
            AgentId: agentId,
            Model: model,
            EventType: eventType,
            Severity: severity,
            Outcome: outcome,
            Summary: redactedSummary,
            DetailsJson: Redact(string.IsNullOrWhiteSpace(detailsJson) ? "{}" : detailsJson),
            OccurredAt: DateTimeOffset.UtcNow);

        lock (_gate)
        {
            if (_memoryQueue.Count >= 2000)
            {
                _memoryQueue.RemoveAt(0);
            }

            _memoryQueue.Add(ev);
            AppendToSpoolLocked(ev);
        }
    }

    public async Task<int> FlushAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _serverBaseUrl is null || string.IsNullOrWhiteSpace(_hostCredential))
        {
            return 0;
        }

        if (Interlocked.Exchange(ref _flushing, 1) != 0)
        {
            return 0;
        }

        try
        {
            var sentTotal = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                List<HostAuditEvent> batch;
                lock (_gate)
                {
                    if (_memoryQueue.Count == 0)
                    {
                        break;
                    }

                    var take = Math.Min(BatchSize, _memoryQueue.Count);
                    batch = _memoryQueue.GetRange(0, take);
                }

                var payload = JsonSerializer.Serialize(new HostAuditBatchWire(batch), HostAuditJsonContext.Default.HostAuditBatchWire);
                var uri = new Uri(_serverBaseUrl, "/v1/internal/team-host/audit-batch");
                using var req = new HttpRequestMessage(HttpMethod.Post, uri)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _hostCredential);
                req.Headers.TryAddWithoutValidation("X-Octopus-Host-Device-Id", _hostDeviceId);

                using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    break;
                }

                lock (_gate)
                {
                    var removeCount = Math.Min(batch.Count, _memoryQueue.Count);
                    _memoryQueue.RemoveRange(0, removeCount);
                    RewriteSpoolLocked();
                }

                sentTotal += batch.Count;
            }

            return sentTotal;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return 0;
        }
        finally
        {
            Interlocked.Exchange(ref _flushing, 0);
        }
    }

    public static string Redact(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return SecretRegex().Replace(value, static m =>
        {
            var prefix = m.Groups["prefix"].Value;
            return string.IsNullOrEmpty(prefix) ? "[REDACTED]" : prefix + "[REDACTED]";
        });
    }

    private void LoadSpoolBestEffort()
    {
        if (string.IsNullOrWhiteSpace(_spoolPath) || !File.Exists(_spoolPath))
        {
            return;
        }

        try
        {
            foreach (var line in File.ReadLines(_spoolPath))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var ev = JsonSerializer.Deserialize(line, HostAuditJsonContext.Default.HostAuditEvent);
                if (ev is not null)
                {
                    _memoryQueue.Add(ev);
                }
            }
        }
        catch
        {
            // Corrupted spool line is ignored to avoid blocking host startup.
        }
    }

    private void AppendToSpoolLocked(HostAuditEvent ev)
    {
        if (string.IsNullOrWhiteSpace(_spoolPath))
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(_spoolPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (File.Exists(_spoolPath) && new FileInfo(_spoolPath).Length > MaxSpoolBytes)
            {
                RewriteSpoolLocked();
                return;
            }

            var line = JsonSerializer.Serialize(ev, HostAuditJsonContext.Default.HostAuditEvent);
            File.AppendAllText(_spoolPath, line + "\n", Encoding.UTF8);
        }
        catch
        {
            // Best-effort local spooling.
        }
    }

    private void RewriteSpoolLocked()
    {
        if (string.IsNullOrWhiteSpace(_spoolPath))
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(_spoolPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tmp = _spoolPath + ".tmp";
            using (var writer = new StreamWriter(tmp, append: false, Encoding.UTF8))
            {
                foreach (var ev in _memoryQueue)
                {
                    writer.WriteLine(JsonSerializer.Serialize(ev, HostAuditJsonContext.Default.HostAuditEvent));
                }
            }

            File.Move(tmp, _spoolPath, overwrite: true);
        }
        catch
        {
            // Best-effort spool compaction.
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _flushTimer?.Dispose();
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    [GeneratedRegex(
        @"(?<prefix>(?:authorization\s*[:=]\s*bearer\s+|(?:api[_-]?key|secret|token|password|passwd)\s*[:=]\s*[""']?))(?<val>[A-Za-z0-9_\-\.]{12,})|(?<raw>(?:sk-[A-Za-z0-9_\-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|AKIA[0-9A-Z]{16}|oht1\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+|oit1\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+|oa1\.[A-Za-z0-9_\-]{12,}))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SecretRegex();
}

internal sealed record HostAuditBatchWire(List<HostAuditEvent> Events);

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(HostAuditEvent))]
[JsonSerializable(typeof(HostAuditBatchWire))]
internal sealed partial class HostAuditJsonContext : JsonSerializerContext;
