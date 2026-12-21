using System.Text.Json;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Storage;

/// <summary>
/// Stores non-secret agent account metadata in <c>&lt;DataDirectory&gt;/accounts.json</c>. Write failures are recorded in
/// <see cref="LastError"/>, never thrown. When constructed with a non-zero write delay, rapid mutations are coalesced onto
/// a background thread and flushed on <see cref="Flush"/> or <see cref="Dispose"/>.
/// </summary>
public sealed class JsonAccountStore : IAccountStore, IDisposable
{
    /// <summary>Default debounce window for desktop app background writes.</summary>
    public static readonly TimeSpan DefaultWriteDelay = TimeSpan.FromMilliseconds(300);

    private readonly string _path;
    private readonly TimeSpan _writeDelay;
    private readonly Lock _gate = new();
    private readonly Lock _writeGate = new();
    private AccountsDocument _current = new();
    private Timer? _timer;
    private byte[]? _lastWrittenUtf8;
    private bool _dirty;
    private bool _disposed;
    private volatile bool _loaded;

    public JsonAccountStore(IAppPaths paths)
        : this(paths, TimeSpan.Zero)
    {
    }

    public JsonAccountStore(IAppPaths paths, TimeSpan writeDelay)
    {
        _path = Path.Combine(paths.DataDirectory, "accounts.json");
        _writeDelay = writeDelay > TimeSpan.Zero ? writeDelay : TimeSpan.Zero;
    }

    public AccountsDocument Current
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
        AccountsDocument loaded;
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

    public void Update(Action<AccountsDocument> mutate)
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
                utf8 = JsonSerializer.SerializeToUtf8Bytes(_current, OctopusJsonContext.FileTypeInfo<AccountsDocument>());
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

    private AccountsDocument Read()
    {
        if (!File.Exists(_path) || !AtomicFile.TryReadAllText(_path, out var text)) return new AccountsDocument();
        try
        {
            return Normalize(JsonSerializer.Deserialize(text, OctopusJsonContext.FileTypeInfo<AccountsDocument>()));
        }
        catch (JsonException)
        {
            AtomicFile.Quarantine(_path);
            return new AccountsDocument();
        }
    }

    public static AccountsDocument Normalize(AccountsDocument? document)
    {
        document ??= new AccountsDocument();
        document.Accounts ??= [];
        var seen = new HashSet<(string Agent, string Id)>();
        document.Accounts.RemoveAll(a =>
            a is null
            || string.IsNullOrWhiteSpace(a.AgentId)
            || string.IsNullOrWhiteSpace(a.Id)
            || !seen.Add((a.AgentId.Trim(), a.Id.Trim())));
        foreach (var account in document.Accounts)
        {
            account.AgentId = account.AgentId.Trim();
            account.Id = account.Id.Trim();
            account.Label = string.IsNullOrWhiteSpace(account.Label) ? account.Id : account.Label.Trim();
            if (string.IsNullOrWhiteSpace(account.Directory)) account.Directory = null;
            if (string.IsNullOrWhiteSpace(account.Identity)) account.Identity = null;
            if (string.IsNullOrWhiteSpace(account.PlanTier)) account.PlanTier = null;
        }
        document.ActiveGlobalAccounts ??= [];
        foreach (var key in document.ActiveGlobalAccounts.Keys.Where(k => string.IsNullOrWhiteSpace(k) || string.IsNullOrWhiteSpace(document.ActiveGlobalAccounts[k])).ToList())
        {
            document.ActiveGlobalAccounts.Remove(key);
        }
        return document;
    }
}
