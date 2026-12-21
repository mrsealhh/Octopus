using System.Text.Json;
using Octopus.Core.Projects;
using Octopus.Platform;

namespace Octopus.Storage;

/// <summary>Persistent store for project-level scheduled agent tasks (<c>~/.octopus/schedules.json</c>).</summary>
public interface IProjectScheduleStore
{
    ProjectSchedulesDocument Current { get; }
    event EventHandler? Changed;
    void Load();
    void Update(Action<ProjectSchedulesDocument> mutate);
    bool TryUpdate(Func<ProjectSchedulesDocument, bool> mutate);
    void Flush();
}

/// <summary>
/// Cross-process safe atomic JSON store for <c>schedules.json</c>.
/// Acquires a short lock file around read-modify-write so simultaneous CLI (<c>octopus schedule</c>) and desktop
/// scheduler mutations never overwrite each other, and watches the data directory so external CLI changes appear
/// immediately in the running desktop app.
/// </summary>
public sealed class JsonProjectScheduleStore : IProjectScheduleStore, IDisposable
{
    private const string FileName = "schedules.json";
    private const string LockFileName = "schedules.json.lock";

    private readonly IAppPaths _paths;
    private readonly bool _enableWatcher;
    private readonly Lock _gate = new();
    private ProjectSchedulesDocument _current = new();
    private bool _loaded;
    private DateTime _lastKnownWriteUtc = DateTime.MinValue;
    private long _lastKnownLength = -1;
    private FileSystemWatcher? _watcher;
    private Timer? _watchDebounce;
    private bool _disposed;

    public JsonProjectScheduleStore(IAppPaths paths, bool enableWatcher = true)
    {
        _paths = paths;
        _enableWatcher = enableWatcher;
    }

    public string FilePath => Path.Combine(_paths.DataDirectory, FileName);
    private string LockFilePath => Path.Combine(_paths.DataDirectory, LockFileName);

    public Exception? LastError { get; private set; }

    public ProjectSchedulesDocument Current
    {
        get
        {
            EnsureLoaded();
            lock (_gate) return _current;
        }
    }

    public event EventHandler? Changed;

    public void Load()
    {
        var loaded = ReadFromDiskWithLock(out var writeUtc, out var length);
        lock (_gate)
        {
            _current = loaded;
            _loaded = true;
            _lastKnownWriteUtc = writeUtc;
            _lastKnownLength = length;
        }
        if (length >= 0)
        {
            EnsureWatcherStarted();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Update(Action<ProjectSchedulesDocument> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        TryUpdate(doc =>
        {
            mutate(doc);
            return true;
        });
    }

    public bool TryUpdate(Func<ProjectSchedulesDocument, bool> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        var changed = false;
        var shouldWatch = false;
        using (AcquireProcessLock())
        {
            lock (_gate)
            {
                // Reload from disk if not loaded yet or if another process (e.g. CLI) wrote a newer copy.
                if (!_loaded || HasDiskChangedUnsafe())
                {
                    _current = ReadFromDiskUnsafe(out _lastKnownWriteUtc, out _lastKnownLength);
                    _loaded = true;
                }

                if (_lastKnownLength >= 0)
                {
                    shouldWatch = true;
                }

                if (mutate(_current))
                {
                    _current = Normalize(_current);
                    WriteToDiskUnsafe(_current);
                    changed = true;
                    shouldWatch = true;
                }
            }
        }

        if (shouldWatch)
        {
            EnsureWatcherStarted();
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        return changed;
    }

    public void Flush()
    {
        // All updates write atomically inside TryUpdate; Flush ensures directory/file exists if already loaded.
        lock (_gate)
        {
            if (!_loaded) return;
        }
    }

    public void Dispose()
    {
        FileSystemWatcher? watcher;
        Timer? debounce;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            debounce = _watchDebounce;
            _watchDebounce = null;
            watcher = _watcher;
            _watcher = null;
        }
        debounce?.Dispose();
        if (watcher is not null)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
    }

    private void EnsureLoaded()
    {
        lock (_gate)
        {
            if (_loaded) return;
        }
        Load();
    }

    private void EnsureWatcherStarted()
    {
        if (!_enableWatcher || _disposed || _watcher is not null)
        {
            return;
        }
        lock (_gate)
        {
            if (!_enableWatcher || _disposed || _watcher is not null)
            {
                return;
            }
            TryStartWatcher();
        }
    }

    private void TryStartWatcher()
    {
        try
        {
            var dir = _paths.DataDirectory;
            if (string.IsNullOrWhiteSpace(dir)) return;
            Directory.CreateDirectory(dir);
            var watcher = new FileSystemWatcher(dir, FileName)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true,
            };
            watcher.Changed += OnWatcherEvent;
            watcher.Created += OnWatcherEvent;
            watcher.Renamed += OnWatcherEvent;
            _watcher = watcher;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException)
        {
            // Watching is a convenience for live CLI sync; Load/TryUpdate still refresh from disk.
        }
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (_disposed) return;
            _watchDebounce ??= new Timer(_ => ReloadIfExternalChange(), null, Timeout.Infinite, Timeout.Infinite);
            try { _watchDebounce.Change(150, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }
    }

    private void ReloadIfExternalChange()
    {
        if (_disposed) return;
        bool shouldReload;
        lock (_gate)
        {
            shouldReload = !_loaded || HasDiskChangedUnsafe();
        }
        if (shouldReload)
        {
            Load();
        }
    }

    private bool HasDiskChangedUnsafe()
    {
        try
        {
            if (!File.Exists(FilePath)) return _lastKnownLength >= 0;
            var info = new FileInfo(FilePath);
            return info.LastWriteTimeUtc != _lastKnownWriteUtc || info.Length != _lastKnownLength;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private ProjectSchedulesDocument ReadFromDiskWithLock(out DateTime writeUtc, out long length)
    {
        using var fileLock = AcquireProcessLock();
        return ReadFromDiskUnsafe(out writeUtc, out length);
    }

    private ProjectSchedulesDocument ReadFromDiskUnsafe(out DateTime writeUtc, out long length)
    {
        writeUtc = DateTime.MinValue;
        length = -1;
        if (!File.Exists(FilePath))
        {
            return new ProjectSchedulesDocument();
        }

        try
        {
            var info = new FileInfo(FilePath);
            writeUtc = info.LastWriteTimeUtc;
            length = info.Length;
            var json = File.ReadAllText(FilePath);
            var parsed = JsonSerializer.Deserialize(json, OctopusJsonContext.FileTypeInfo<ProjectSchedulesDocument>());
            return Normalize(parsed);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            LastError = e;
            if (e is JsonException)
            {
                AtomicFile.Quarantine(FilePath);
                writeUtc = DateTime.MinValue;
                length = -1;
            }
            return new ProjectSchedulesDocument();
        }
    }

    private void WriteToDiskUnsafe(ProjectSchedulesDocument doc)
    {
        try
        {
            Directory.CreateDirectory(_paths.DataDirectory);
            AtomicFile.WriteJson(FilePath, doc, OctopusJsonContext.FileTypeInfo<ProjectSchedulesDocument>());
            var info = new FileInfo(FilePath);
            _lastKnownWriteUtc = info.LastWriteTimeUtc;
            _lastKnownLength = info.Length;
            LastError = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LastError = e;
        }
    }

    private FileStream? AcquireProcessLock()
    {
        try
        {
            Directory.CreateDirectory(_paths.DataDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var deadline = Environment.TickCount64 + 2500;
        while (true)
        {
            try
            {
                return new FileStream(LockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                Thread.Sleep(20);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    public static ProjectSchedulesDocument Normalize(ProjectSchedulesDocument? doc)
    {
        doc ??= new ProjectSchedulesDocument();
        doc.Version = doc.Version <= 0 ? 1 : doc.Version;
        doc.Schedules ??= [];
        doc.Schedules.RemoveAll(s => s is null);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var clean = new List<ProjectSchedule>(doc.Schedules.Count);
        foreach (var s in doc.Schedules)
        {
            if (string.IsNullOrWhiteSpace(s.Id) || !seen.Add(s.Id.Trim()))
            {
                s.Id = Guid.NewGuid().ToString("N")[..8];
                seen.Add(s.Id);
            }
            else
            {
                s.Id = s.Id.Trim();
            }

            s.ProjectId = s.ProjectId?.Trim() ?? "";
            s.Title = s.Title?.Trim() ?? "";
            s.AgentId = s.AgentId?.Trim() ?? "";
            s.Model = string.IsNullOrWhiteSpace(s.Model) ? null : s.Model.Trim();
            s.Effort = string.IsNullOrWhiteSpace(s.Effort) ? null : s.Effort.Trim();
            s.Prompt = s.Prompt?.Trim() ?? "";
            s.TimeOfDay = string.IsNullOrWhiteSpace(s.TimeOfDay) ? null : s.TimeOfDay.Trim();
            s.Cron = string.IsNullOrWhiteSpace(s.Cron) ? null : s.Cron.Trim();
            s.DaysOfWeek = s.DaysOfWeek is null ? null : ProjectScheduleCalculator.NormalizeDays(s.DaysOfWeek);
            s.TimeZoneId = string.IsNullOrWhiteSpace(s.TimeZoneId) ? TimeZoneInfo.Local.Id : s.TimeZoneId.Trim();
            s.CreatedBy = string.IsNullOrWhiteSpace(s.CreatedBy) ? null : s.CreatedBy.Trim();
            s.LastSessionItemId = string.IsNullOrWhiteSpace(s.LastSessionItemId) ? null : s.LastSessionItemId.Trim();
            s.LastRunError = string.IsNullOrWhiteSpace(s.LastRunError) ? null : s.LastRunError.Trim();
            s.RunCount = Math.Max(0, s.RunCount);
            s.RecentRuns ??= [];
            s.RecentRuns.RemoveAll(r => r is null);
            if (s.RecentRuns.Count > ProjectScheduleCalculator.MaxRecentRuns)
            {
                s.RecentRuns.RemoveRange(0, s.RecentRuns.Count - ProjectScheduleCalculator.MaxRecentRuns);
            }
            clean.Add(s);
        }

        doc.Schedules = clean;
        return doc;
    }
}
