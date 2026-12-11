using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Octopus.Plugins.Runtime;

/// <summary>
/// Single shared timer scheduler per <see cref="PluginHost"/>: replaces up to 1,000 individual
/// <see cref="System.Threading.Timer"/> allocations per plugin with one timer and a min-heap priority queue.
/// </summary>
internal sealed class PluginTimerScheduler(Action<long> onFire, Action<string> onWarn) : IDisposable
{
    public const int MaxActiveTimers = 1000;
    public const long BackgroundMinIntervalMs = 1000;
    private static readonly long MaxDueDeltaMs = (long)TimeSpan.FromDays(24).TotalMilliseconds;

    private readonly object _gate = new();
    private readonly Dictionary<long, Entry> _entries = [with(capacity: 8)];
    private readonly PriorityQueue<(long Id, long Generation), long> _queue = new(8);
    private Timer? _timer;
    private long _nextGeneration;
    private bool _backgroundThrottled;
    private bool _disposed;

    public int ActiveCount
    {
        get { lock (_gate) return _entries.Count; }
    }

    public bool IsBackgroundThrottled
    {
        get { lock (_gate) return _backgroundThrottled; }
    }

    public void SetBackgroundThrottled(bool throttled)
    {
        lock (_gate)
        {
            if (_disposed || _backgroundThrottled == throttled) return;
            _backgroundThrottled = throttled;
            if (throttled || _entries.Count == 0) return;

            // Returning to foreground: pull any throttled short repeating timers back to their native cadence.
            var now = NowMs();
            List<long>? ids = null;
            foreach (var (id, entry) in _entries)
            {
                if (entry.Repeat && entry.IntervalMs < BackgroundMinIntervalMs && entry.DueMs > now + entry.IntervalMs)
                {
                    (ids ??= [with(capacity: 4)]).Add(id);
                }
            }
            if (ids is null) return;
            foreach (var id in ids)
            {
                var entry = _entries[id];
                var due = now + entry.IntervalMs;
                var gen = ++_nextGeneration;
                _entries[id] = entry with { DueMs = due, Generation = gen };
                _queue.Enqueue((id, gen), due);
            }
            ArmLocked(now);
        }
    }

    public void Set(long id, long delayMs, bool repeat)
    {
        var clampedMs = Math.Clamp(delayMs, 16, MaxDueDeltaMs);
        lock (_gate)
        {
            if (_disposed) return;
            if (!_entries.ContainsKey(id) && _entries.Count >= MaxActiveTimers)
            {
                onWarn($"More than {MaxActiveTimers} active timers; this one is ignored.");
                return;
            }
            var now = NowMs();
            var effectiveMs = repeat && _backgroundThrottled ? Math.Max(clampedMs, BackgroundMinIntervalMs) : clampedMs;
            var due = now + effectiveMs;
            var gen = ++_nextGeneration;
            _entries[id] = new Entry(due, clampedMs, repeat, gen);
            _queue.Enqueue((id, gen), due);
            ArmLocked(now);
        }
    }

    public bool Clear(long id)
    {
        lock (_gate)
        {
            if (!_entries.Remove(id)) return false;
            if (_entries.Count == 0)
            {
                _queue.Clear();
                _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
            return true;
        }
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            _entries.Clear();
            _queue.Clear();
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    public void Dispose()
    {
        Timer? timer;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _entries.Clear();
            _queue.Clear();
            timer = _timer;
            _timer = null;
        }
        timer?.Dispose();
    }

    private void OnTimerTick(object? state)
    {
        List<long>? ready = null;
        lock (_gate)
        {
            if (_disposed) return;
            var now = NowMs();
            while (_queue.TryPeek(out var item, out var due) && due <= now)
            {
                _queue.Dequeue();
                if (!_entries.TryGetValue(item.Id, out var entry) || entry.Generation != item.Generation)
                {
                    continue;
                }
                (ready ??= [with(capacity: 4)]).Add(item.Id);
                if (entry.Repeat)
                {
                    var effectiveMs = _backgroundThrottled ? Math.Max(entry.IntervalMs, BackgroundMinIntervalMs) : entry.IntervalMs;
                    var nextDue = now + effectiveMs;
                    var nextGen = ++_nextGeneration;
                    _entries[item.Id] = entry with { DueMs = nextDue, Generation = nextGen };
                    _queue.Enqueue((item.Id, nextGen), nextDue);
                }
                else
                {
                    _entries.Remove(item.Id);
                }
            }
            ArmLocked(now);
        }

        if (ready is null) return;
        foreach (var id in ready)
        {
            onFire(id);
        }
    }

    private void ArmLocked(long now)
    {
        while (_queue.TryPeek(out var item, out var due))
        {
            if (!_entries.TryGetValue(item.Id, out var entry) || entry.Generation != item.Generation)
            {
                _queue.Dequeue();
                continue;
            }
            var waitMs = Math.Clamp(due - now, 1, MaxDueDeltaMs);
            _timer ??= new Timer(OnTimerTick, null, Timeout.Infinite, Timeout.Infinite);
            try { _timer.Change(waitMs, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
            return;
        }
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private static long NowMs() => Environment.TickCount64;

    private readonly record struct Entry(long DueMs, long IntervalMs, bool Repeat, long Generation);
}

internal readonly record struct TimerSetOp(long Id, long DelayMs, bool Repeat);
internal readonly record struct TimerClearOp(long Id);
internal readonly record struct RequestCancelOp(long Id);

/// <summary>
/// C# 15 non-boxing union for hot-path control notifications (<c>timer.set</c>, <c>timer.clear</c>, <c>request.cancel</c>).
/// Parsed via stack-allocated <see cref="Utf8JsonReader"/> with zero <see cref="System.Text.Json.Nodes.JsonNode"/> DOM allocations.
/// </summary>
[Union]
internal readonly struct FastControlNotify : IUnion
{
    private enum Kind : byte
    {
        None,
        TimerSet,
        TimerClear,
        RequestCancel,
    }

    private readonly Kind _kind;
    private readonly long _id;
    private readonly long _delayMs;
    private readonly bool _repeat;

    public FastControlNotify(TimerSetOp value)
    {
        _kind = Kind.TimerSet;
        _id = value.Id;
        _delayMs = value.DelayMs;
        _repeat = value.Repeat;
    }

    public FastControlNotify(TimerClearOp value)
    {
        _kind = Kind.TimerClear;
        _id = value.Id;
    }

    public FastControlNotify(RequestCancelOp value)
    {
        _kind = Kind.RequestCancel;
        _id = value.Id;
    }

    public bool HasValue => _kind != Kind.None;

    public object? Value => _kind switch
    {
        Kind.TimerSet => new TimerSetOp(_id, _delayMs, _repeat),
        Kind.TimerClear => new TimerClearOp(_id),
        Kind.RequestCancel => new RequestCancelOp(_id),
        _ => null,
    };

    public bool TryGetValue(out TimerSetOp value)
    {
        if (_kind == Kind.TimerSet)
        {
            value = new TimerSetOp(_id, _delayMs, _repeat);
            return true;
        }
        value = default;
        return false;
    }

    public bool TryGetValue(out TimerClearOp value)
    {
        if (_kind == Kind.TimerClear)
        {
            value = new TimerClearOp(_id);
            return true;
        }
        value = default;
        return false;
    }

    public bool TryGetValue(out RequestCancelOp value)
    {
        if (_kind == Kind.RequestCancel)
        {
            value = new RequestCancelOp(_id);
            return true;
        }
        value = default;
        return false;
    }

    public static bool TryParse(string method, string json, out FastControlNotify command)
    {
        command = default;
        if (method is not ("timer.set" or "timer.clear" or "request.cancel")) return false;
        if (string.IsNullOrEmpty(json)) return true;

        var maxBytes = Encoding.UTF8.GetMaxByteCount(json.Length);
        var utf8 = maxBytes <= 256 ? stackalloc byte[256] : new byte[maxBytes];
        var written = Encoding.UTF8.GetBytes(json, utf8);

        long? id = null;
        var ms = 16L;
        var repeat = false;

        try
        {
            var reader = new Utf8JsonReader(utf8[..written]);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return true;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                var isId = reader.ValueTextEquals("id"u8);
                var isMs = !isId && reader.ValueTextEquals("ms"u8);
                var isRepeat = !isId && !isMs && reader.ValueTextEquals("repeat"u8);
                if (!reader.Read()) break;

                if (isId && reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out var rawId) && double.IsFinite(rawId))
                {
                    id = (long)rawId;
                }
                else if (isMs && reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out var rawMs) && double.IsFinite(rawMs))
                {
                    ms = (long)rawMs;
                }
                else if (isRepeat && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                {
                    repeat = reader.GetBoolean();
                }
                else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }
            }
        }
        catch (JsonException)
        {
            return true;
        }

        if (id is not { } validId) return true;
        command = method switch
        {
            "timer.set" => new TimerSetOp(validId, ms, repeat),
            "timer.clear" => new TimerClearOp(validId),
            "request.cancel" => new RequestCancelOp(validId),
            _ => default,
        };
        return true;
    }
}
