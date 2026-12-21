using System.Text.Json;
using Octopus.Core.Sandboxes;
using Octopus.Platform;

namespace Octopus.Storage;

/// <summary>
/// Stores non-secret sandbox profile definitions in <c>&lt;DataDirectory&gt;/sandboxes.json</c>. Write failures are recorded
/// in <see cref="LastError"/>, never thrown. When constructed with a non-zero write delay, rapid mutations are coalesced
/// onto a background thread and flushed on <see cref="Flush"/> or <see cref="Dispose"/>.
/// </summary>
public sealed class JsonSandboxStore : ISandboxStore, IDisposable
{
    /// <summary>Default debounce window for desktop app background writes.</summary>
    public static readonly TimeSpan DefaultWriteDelay = TimeSpan.FromMilliseconds(300);

    private readonly string _path;
    private readonly TimeSpan _writeDelay;
    private readonly Lock _gate = new();
    private readonly Lock _writeGate = new();
    private SandboxesDocument _current = new();
    private Timer? _timer;
    private byte[]? _lastWrittenUtf8;
    private bool _dirty;
    private bool _disposed;
    private volatile bool _loaded;

    public JsonSandboxStore(IAppPaths paths)
        : this(paths, TimeSpan.Zero)
    {
    }

    public JsonSandboxStore(IAppPaths paths, TimeSpan writeDelay)
    {
        _path = Path.Combine(paths.DataDirectory, "sandboxes.json");
        _writeDelay = writeDelay > TimeSpan.Zero ? writeDelay : TimeSpan.Zero;
    }

    public SandboxesDocument Current
    {
        get
        {
            EnsureLoaded();
            return _current;
        }
    }

    public Exception? LastError { get; private set; }

    public event EventHandler? Changed;

    public void Load()
    {
        Flush();
        SandboxesDocument loaded;
        lock (_writeGate)
        {
            loaded = Read();
            _lastWrittenUtf8 = null;
        }
        lock (_gate)
        {
            _current = loaded;
            _loaded = true;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Update(Action<SandboxesDocument> mutate)
    {
        EnsureLoaded();
        var writeNow = false;
        lock (_gate)
        {
            mutate(_current);
            _current = Normalize(_current);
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
                utf8 = JsonSerializer.SerializeToUtf8Bytes(_current, OctopusJsonContext.FileTypeInfo<SandboxesDocument>());
            }

            if (_lastWrittenUtf8 is not null && utf8.AsSpan().SequenceEqual(_lastWrittenUtf8))
            {
                LastError = null;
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

    private void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_writeGate)
        {
            if (_loaded) return;
            var loaded = Read();
            lock (_gate)
            {
                if (_loaded) return;
                _current = loaded;
                _loaded = true;
            }
        }
    }

    private SandboxesDocument Read()
    {
        if (!File.Exists(_path) || !AtomicFile.TryReadAllText(_path, out var text)) return new SandboxesDocument();
        try
        {
            return Normalize(JsonSerializer.Deserialize(text, OctopusJsonContext.FileTypeInfo<SandboxesDocument>()));
        }
        catch (JsonException)
        {
            AtomicFile.Quarantine(_path);
            return new SandboxesDocument();
        }
    }

    public static SandboxesDocument Normalize(SandboxesDocument? document)
    {
        document ??= new SandboxesDocument();
        document.Profiles ??= [];
        HashSet<string> seen = [with(StringComparer.Ordinal)];
        document.Profiles.RemoveAll(p =>
            p is null
            || string.IsNullOrWhiteSpace(p.Id)
            || !seen.Add(p.Id.Trim()));

        foreach (var profile in document.Profiles)
        {
            profile.Id = profile.Id.Trim();
            profile.Name = string.IsNullOrWhiteSpace(profile.Name) ? profile.Id : profile.Name.Trim();
            profile.Endpoint = string.IsNullOrWhiteSpace(profile.Endpoint) ? null : profile.Endpoint.Trim();
            profile.SshHost = string.IsNullOrWhiteSpace(profile.SshHost) ? null : profile.SshHost.Trim();
            profile.CloudPool = string.IsNullOrWhiteSpace(profile.CloudPool) ? null : profile.CloudPool.Trim();
            profile.Image = string.IsNullOrWhiteSpace(profile.Image) ? SandboxProfile.DefaultImage : profile.Image.Trim();
            profile.Shell = string.IsNullOrWhiteSpace(profile.Shell) ? SandboxProfile.DefaultShell : profile.Shell.Trim();

            profile.InitCommands = (profile.InitCommands ?? [])
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .ToList();

            profile.MountPolicy ??= new SandboxMountPolicy();
            profile.MountPolicy.ContainerWorkdir = string.IsNullOrWhiteSpace(profile.MountPolicy.ContainerWorkdir)
                ? "/workspace"
                : profile.MountPolicy.ContainerWorkdir.Trim();
            if (!profile.MountPolicy.ContainerWorkdir.StartsWith('/'))
            {
                profile.MountPolicy.ContainerWorkdir = "/" + profile.MountPolicy.ContainerWorkdir;
            }
            profile.MountPolicy.ReadOnlyExtraMounts ??= [];
            foreach (var key in profile.MountPolicy.ReadOnlyExtraMounts.Keys.Where(string.IsNullOrWhiteSpace).ToList())
            {
                profile.MountPolicy.ReadOnlyExtraMounts.Remove(key);
            }

            profile.EnvAllowlist = (profile.EnvAllowlist ?? [])
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();

            profile.AllowedDomains = (profile.AllowedDomains ?? [])
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d.Trim().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToList();

            profile.ExtraEnv ??= [];
            foreach (var key in profile.ExtraEnv.Keys.Where(string.IsNullOrWhiteSpace).ToList())
            {
                profile.ExtraEnv.Remove(key);
            }

            profile.Resources ??= new SandboxResourceLimits();
            profile.Resources.CpuMilli = Math.Clamp(profile.Resources.CpuMilli, 0, 128_000);
            profile.Resources.MemoryMb = Math.Clamp(profile.Resources.MemoryMb, 0, 512_000);
            profile.Resources.PidsLimit = Math.Clamp(profile.Resources.PidsLimit, 0, 65_536);
            profile.Resources.IdleStopMinutes = Math.Clamp(profile.Resources.IdleStopMinutes, 0, 10_080);

            profile.ExposedPorts = (profile.ExposedPorts ?? [])
                .Where(p => p is >= 1 and <= 65535)
                .Distinct()
                .Order()
                .ToList();
        }

        if (!string.IsNullOrWhiteSpace(document.DefaultProfileId))
        {
            document.DefaultProfileId = document.DefaultProfileId.Trim();
            if (!document.Profiles.Any(p => string.Equals(p.Id, document.DefaultProfileId, StringComparison.Ordinal)))
            {
                document.DefaultProfileId = document.Profiles.FirstOrDefault()?.Id;
            }
        }
        else
        {
            document.DefaultProfileId = document.Profiles.FirstOrDefault()?.Id;
        }

        return document;
    }
}
