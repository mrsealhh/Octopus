using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.Mobile.Common;

/// <summary>
/// Persists per-session read timestamps and a first-launch <see cref="BaselineUtc"/> watermark so historical
/// completions never flood unread badges, while newly completed sessions stay unread until opened or cleared
/// via <see cref="MarkAllRead"/>. Uses source-generated JSON serialization (100% NativeAOT-safe).
/// </summary>
public sealed class MobileSessionReadStore
{
    private const string FileName = "session-reads.json";
    private const int MaxStoredEntries = 1000;
    private static readonly TimeSpan RetentionWindow = TimeSpan.FromDays(30);

    private readonly object _gate = new();
    private readonly object _ioGate = new();
    private string? _filePath;
    private DateTimeOffset _baselineUtc = DateTimeOffset.UtcNow;
    private Dictionary<string, DateTimeOffset> _readAtUtc = new(StringComparer.Ordinal);

    public static MobileSessionReadStore Current { get; } = new();

    public event Action? Changed;

    /// <summary>UTC watermark below or at which completed sessions are treated as already read.</summary>
    public DateTimeOffset BaselineUtc
    {
        get
        {
            lock (_gate) return _baselineUtc;
        }
    }

    /// <summary>Loads persisted read state from <paramref name="dataDirectory"/>; initializes and persists <see cref="BaselineUtc"/> on first launch.</summary>
    public void Load(string? dataDirectory, DateTimeOffset? now = null)
    {
        var currentNow = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var shouldPersist = false;
        lock (_gate)
        {
            _filePath = string.IsNullOrWhiteSpace(dataDirectory) ? null : Path.Combine(dataDirectory, FileName);
            _readAtUtc = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            _baselineUtc = currentNow;

            if (_filePath is not null && File.Exists(_filePath))
            {
                try
                {
                    var json = File.ReadAllText(_filePath);
                    if (JsonSerializer.Deserialize(json, MobileSessionReadJsonContext.Default.MobileSessionReadData) is { } data
                        && data.BaselineUtc != default)
                    {
                        _baselineUtc = data.BaselineUtc.ToUniversalTime();
                        if (data.ReadAtUtc is { Count: > 0 })
                        {
                            foreach (var (key, ts) in data.ReadAtUtc)
                            {
                                if (!string.IsNullOrWhiteSpace(key) && ts != default)
                                {
                                    _readAtUtc[key] = ts.ToUniversalTime();
                                }
                            }
                        }
                    }
                    else
                    {
                        shouldPersist = true;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                    shouldPersist = true;
                }
            }
            else if (_filePath is not null)
            {
                shouldPersist = true;
            }
        }

        if (shouldPersist)
        {
            SaveSnapshot();
        }
        Changed?.Invoke();
    }

    /// <summary>Returns true when a completed session timestamp is newer than both <see cref="BaselineUtc"/> and its last read timestamp.</summary>
    public bool IsUnread(string hostId, string sessionId, DateTimeOffset? completedAt)
    {
        if (completedAt is null || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }
        var completedUtc = completedAt.Value.ToUniversalTime();
        var key = KeyOf(hostId, sessionId);
        lock (_gate)
        {
            if (completedUtc <= _baselineUtc) return false;
            if (_readAtUtc.TryGetValue(key, out var readAt) && readAt >= completedUtc) return false;
            return true;
        }
    }

    /// <summary>Marks <paramref name="sessionId"/> on <paramref name="hostId"/> as read at <paramref name="at"/> (defaults to UTC now).</summary>
    public void MarkRead(string hostId, string sessionId, DateTimeOffset? at = null)
    {
        if (string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(sessionId)) return;
        var timestamp = (at ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var key = KeyOf(hostId, sessionId);
        var changed = false;
        lock (_gate)
        {
            if (!_readAtUtc.TryGetValue(key, out var existing) || timestamp > existing)
            {
                _readAtUtc[key] = timestamp;
                PruneLocked(timestamp);
                changed = true;
            }
        }
        if (changed)
        {
            SaveSnapshot();
            Changed?.Invoke();
        }
    }

    /// <summary>Advances <see cref="BaselineUtc"/> to mark all currently completed sessions as read.</summary>
    public void MarkAllRead(DateTimeOffset? at = null)
    {
        var timestamp = (at ?? DateTimeOffset.UtcNow).ToUniversalTime();
        lock (_gate)
        {
            if (timestamp > _baselineUtc)
            {
                _baselineUtc = timestamp;
            }
            foreach (var key in _readAtUtc.Where(kv => kv.Value <= _baselineUtc).Select(kv => kv.Key).ToList())
            {
                _readAtUtc.Remove(key);
            }
        }
        SaveSnapshot();
        Changed?.Invoke();
    }

    /// <summary>Resets in-memory state for deterministic unit tests (no file path).</summary>
    internal void ResetForTests(DateTimeOffset? baselineUtc = null)
    {
        lock (_gate)
        {
            _filePath = null;
            _baselineUtc = (baselineUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
            _readAtUtc.Clear();
        }
        Changed?.Invoke();
    }

    private void PruneLocked(DateTimeOffset nowUtc)
    {
        var cutoff = nowUtc - RetentionWindow;
        foreach (var key in _readAtUtc.Where(kv => kv.Value < cutoff || kv.Value <= _baselineUtc).Select(kv => kv.Key).ToList())
        {
            _readAtUtc.Remove(key);
        }
        if (_readAtUtc.Count > MaxStoredEntries)
        {
            var toRemove = _readAtUtc
                .OrderBy(kv => kv.Value)
                .Take(_readAtUtc.Count - MaxStoredEntries)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var key in toRemove) _readAtUtc.Remove(key);
        }
    }

    private void SaveSnapshot()
    {
        string? path;
        MobileSessionReadData snapshot;
        lock (_gate)
        {
            path = _filePath;
            if (path is null) return;
            snapshot = new MobileSessionReadData
            {
                BaselineUtc = _baselineUtc,
                ReadAtUtc = new Dictionary<string, DateTimeOffset>(_readAtUtc, StringComparer.Ordinal),
            };
        }

        lock (_ioGate)
        {
            string? tempPath = null;
            try
            {
                var dir = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(dir);
                var json = JsonSerializer.Serialize(snapshot, MobileSessionReadJsonContext.Default.MobileSessionReadData);
                tempPath = Path.Combine(dir, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, path, overwrite: true);
                tempPath = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
            finally
            {
                if (tempPath is not null && File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
        }
    }

    internal static string KeyOf(string hostId, string sessionId) => $"{hostId}\0{sessionId}";
}

internal sealed class MobileSessionReadData
{
    public DateTimeOffset BaselineUtc { get; set; }
    public Dictionary<string, DateTimeOffset> ReadAtUtc { get; set; } = new(StringComparer.Ordinal);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(MobileSessionReadData))]
internal sealed partial class MobileSessionReadJsonContext : JsonSerializerContext;
