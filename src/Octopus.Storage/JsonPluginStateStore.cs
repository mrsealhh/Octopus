using System.Text.Json;
using Octopus.Core.Plugins;
using Octopus.Platform;

namespace Octopus.Storage;

/// <summary>
/// Stores plugin state in <c>&lt;DataDirectory&gt;/plugins.json</c>. Write failures are recorded in
/// <see cref="LastError"/>, never thrown. When constructed with a non-zero write delay, rapid mutations are
/// coalesced onto a background thread and flushed on <see cref="Flush"/> or <see cref="Dispose"/>.
/// </summary>
public sealed class JsonPluginStateStore : IPluginStateStore, IDisposable
{
    /// <summary>How many crash times are kept per plugin (the back-off only looks at the last few minutes).</summary>
    public const int MaxCrashesKept = 10;

    /// <summary>Default debounce window for desktop app background writes.</summary>
    public static readonly TimeSpan DefaultWriteDelay = TimeSpan.FromMilliseconds(300);

    private readonly string _path;
    private readonly TimeSpan _writeDelay;
    private readonly Lock _gate = new();
    private readonly Lock _writeGate = new();
    private Timer? _timer;
    private byte[]? _lastWrittenUtf8;
    private bool _dirty;
    private bool _disposed;

    public JsonPluginStateStore(IAppPaths paths)
        : this(paths, TimeSpan.Zero)
    {
    }

    public JsonPluginStateStore(IAppPaths paths, TimeSpan writeDelay)
    {
        _path = Path.Combine(paths.DataDirectory, "plugins.json");
        _writeDelay = writeDelay > TimeSpan.Zero ? writeDelay : TimeSpan.Zero;
    }

    public PluginsDocument Current { get; private set; } = new();

    /// <summary>The last failure to write the file; null when the last write succeeded.</summary>
    public Exception? LastError { get; private set; }

    public event EventHandler? Changed;

    public void Load()
    {
        Flush();
        PluginsDocument loaded;
        lock (_writeGate)
        {
            loaded = Read();
            _lastWrittenUtf8 = null;
        }
        lock (_gate)
        {
            Current = loaded;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Update(Action<PluginsDocument> mutate)
    {
        var writeNow = false;
        lock (_gate)
        {
            mutate(Current);
            Current = Normalize(Current);
            _dirty = true;
            if (_writeDelay == TimeSpan.Zero || _disposed)
            {
                writeNow = true;
            }
            else
            {
                _timer ??= new Timer(_ => WritePending());
                _timer.Change(_writeDelay, Timeout.InfiniteTimeSpan);
            }
        }
        if (writeNow)
        {
            WritePending();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Flush()
    {
        lock (_gate)
        {
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        WritePending();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
        WritePending();
    }

    private void WritePending()
    {
        lock (_writeGate)
        {
            byte[] utf8;
            lock (_gate)
            {
                if (!_dirty)
                {
                    return;
                }
                _dirty = false;
                utf8 = JsonSerializer.SerializeToUtf8Bytes(Current, OctopusJsonContext.FileTypeInfo<PluginsDocument>());
            }

            if (_lastWrittenUtf8 is not null && utf8.AsSpan().SequenceEqual(_lastWrittenUtf8))
            {
                return;
            }

            try
            {
                AtomicFile.WriteAllBytes(_path, utf8);
                _lastWrittenUtf8 = utf8;
                LastError = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                LastError = e;
            }
        }
    }

    private PluginsDocument Read()
    {
        if (!File.Exists(_path) || !AtomicFile.TryReadAllText(_path, out var text)) return new PluginsDocument();
        try
        {
            return Normalize(JsonSerializer.Deserialize(text, OctopusJsonContext.FileTypeInfo<PluginsDocument>()));
        }
        catch (JsonException)
        {
            // Kept for inspection; starting empty means no plugin is enabled and nothing is granted.
            AtomicFile.Quarantine(_path);
            return new PluginsDocument();
        }
    }

    /// <summary>Fills in what a hand-edited or older file may lack and drops entries that cannot be right.</summary>
    internal static PluginsDocument Normalize(PluginsDocument? document)
    {
        document ??= new PluginsDocument();
        document.Plugins ??= [];
        foreach (var key in document.Plugins.Keys.Where(k => string.IsNullOrWhiteSpace(k) || document.Plugins[k] is null).ToList())
        {
            document.Plugins.Remove(key);
        }
        foreach (var record in document.Plugins.Values)
        {
            record.Grants ??= [];
            record.ScopedGrants ??= [];
            record.ScopedGrants.RemoveAll(g => g is null || string.IsNullOrWhiteSpace(g.Key));
            record.ScopedDenied ??= [];
            record.ScopedDenied.RemoveAll(g => g is null || string.IsNullOrWhiteSpace(g.Key));
            record.PathGrants ??= [];
            record.PathGrants.RemoveAll(g => g is null || string.IsNullOrWhiteSpace(g.Path) || string.IsNullOrWhiteSpace(g.Scope));
            record.Denied ??= [];
            record.Crashes ??= [];
            if (record.Crashes.Count > MaxCrashesKept)
            {
                record.Crashes = record.Crashes.OrderBy(t => t).TakeLast(MaxCrashesKept).ToList();
            }
        }
        return document;
    }
}
