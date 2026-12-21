using System.Globalization;
using AwAUI.UI;

namespace Octopus.App.Common;

/// <summary>
/// Thread-safe, memory-bounded LRU cache for disk-backed <see cref="ImageSource"/> entries.
/// Enforces both entry-count and raw-byte ceilings and throttles repeated <see cref="File.Exists"/> /
/// <see cref="File.GetLastWriteTimeUtc(string)"/> probes during UI rebuilds via a short stat TTL.
/// </summary>
internal sealed class AwBoundedImageCache
{
    private readonly string _keyPrefix;
    private readonly int _maxEntries;
    private readonly long _maxTotalBytes;
    private readonly long _maxSingleFileBytes;
    private readonly long _statTtlMs;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> _lru = new();
    private long _totalBytes;

    public AwBoundedImageCache(
        string keyPrefix,
        int maxEntries,
        long maxTotalBytes,
        long maxSingleFileBytes,
        long statTtlMs = 5_000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPrefix);
        _keyPrefix = keyPrefix;
        _maxEntries = Math.Max(1, maxEntries);
        _maxTotalBytes = Math.Max(1, maxTotalBytes);
        _maxSingleFileBytes = Math.Max(1, maxSingleFileBytes);
        _statTtlMs = Math.Max(0, statTtlMs);
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public long TotalBytes
    {
        get
        {
            lock (_gate)
            {
                return _totalBytes;
            }
        }
    }

    public ImageSource? TryLoad(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var nowMs = Environment.TickCount64;
        CacheEntry? existing = null;
        lock (_gate)
        {
            if (_entries.TryGetValue(path, out var node))
            {
                existing = node.Value;
                if (_statTtlMs > 0 && (nowMs - existing.LastStatMs) < _statTtlMs)
                {
                    TouchLocked(node);
                    return existing.Source;
                }
            }
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                Remove(path);
                return null;
            }

            var ticks = info.LastWriteTimeUtc.Ticks;
            if (existing is not null && existing.WriteTicksUtc == ticks)
            {
                lock (_gate)
                {
                    if (_entries.TryGetValue(path, out var node) && node.Value.WriteTicksUtc == ticks)
                    {
                        node.Value.LastStatMs = nowMs;
                        TouchLocked(node);
                        return node.Value.Source;
                    }
                }
            }

            var fileLength = info.Length;
            if (fileLength <= 0 || fileLength > _maxSingleFileBytes)
            {
                Put(path, ticks, nowMs, byteSize: 0, source: null);
                return null;
            }

            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0 || bytes.Length > _maxSingleFileBytes)
            {
                Put(path, ticks, nowMs, byteSize: 0, source: null);
                return null;
            }

            var cacheKey = string.Create(CultureInfo.InvariantCulture, $"{_keyPrefix}:{path}:{ticks}");
            var source = ImageSource.FromBytes(bytes, cacheKey);
            Put(path, ticks, nowMs, bytes.Length, source);
            return source;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    public void Remove(string path)
    {
        lock (_gate)
        {
            if (_entries.Remove(path, out var node))
            {
                _totalBytes = Math.Max(0, _totalBytes - node.Value.ByteSize);
                _lru.Remove(node);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _lru.Clear();
            _totalBytes = 0;
        }
    }

    private void Put(string path, long writeTicksUtc, long nowMs, long byteSize, ImageSource? source)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(path, out var existingNode))
            {
                _totalBytes = Math.Max(0, _totalBytes - existingNode.Value.ByteSize);
                _lru.Remove(existingNode);
                _entries.Remove(path);
            }

            var entry = new CacheEntry(path, writeTicksUtc, nowMs, byteSize, source);
            var node = new LinkedListNode<CacheEntry>(entry);
            _lru.AddFirst(node);
            _entries[path] = node;
            _totalBytes += byteSize;

            while ((_entries.Count > _maxEntries || _totalBytes > _maxTotalBytes) && _lru.Last is { } oldest && !ReferenceEquals(oldest, node))
            {
                _lru.RemoveLast();
                if (_entries.Remove(oldest.Value.Path))
                {
                    _totalBytes = Math.Max(0, _totalBytes - oldest.Value.ByteSize);
                }
            }
        }
    }

    private void TouchLocked(LinkedListNode<CacheEntry> node)
    {
        if (!ReferenceEquals(_lru.First, node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
        }
    }

    private sealed class CacheEntry(string path, long writeTicksUtc, long lastStatMs, long byteSize, ImageSource? source)
    {
        public string Path { get; } = path;

        public long WriteTicksUtc { get; } = writeTicksUtc;

        public long LastStatMs { get; set; } = lastStatMs;

        public long ByteSize { get; } = byteSize;

        public ImageSource? Source { get; } = source;
    }
}
