using AwA.Arc.Terminal;
using Octopus.Core.Terminals;

namespace Octopus.Terminal.AwAUI;

/// <summary>
/// The running terminal sessions by key (the id of the item they belong to). A session here does not depend on a view:
/// it can be started before its tab was ever shown (for a view on another device) and the tab takes it over when it
/// appears. Whoever closes the item closes the session through here. Safe to use from any thread.
/// </summary>
public sealed class TerminalSessionRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TerminalSession> _sessions = new(StringComparer.Ordinal);

    /// <summary>A session was started or closed; the argument is its key. Raised on the thread that did it.</summary>
    public event Action<string>? Changed;

    /// <summary>The keys of the sessions that exist now.</summary>
    public IReadOnlyList<string> Keys
    {
        get { lock (_gate) return [.. _sessions.Keys]; }
    }

    public TerminalSession? Find(string key)
    {
        lock (_gate) return _sessions.GetValueOrDefault(key);
    }

    public TerminalSession GetOrStart(string key, LaunchSpec spec, ITerminalConnectionFactory factory, TerminalSize size,
        TerminalPalette palette, ColorScheme scheme, int scrollbackLines, out bool created, bool advertiseOsc52 = false) =>
        GetOrStart(key, _ => new TerminalLaunch(spec), factory, size, palette, scheme, scrollbackLines, out created, advertiseOsc52);

    public TerminalSession GetOrStart(string key, Func<string, TerminalLaunch> launchFactory, ITerminalConnectionFactory factory, TerminalSize size,
        TerminalPalette palette, ColorScheme scheme, int scrollbackLines, out bool created, bool advertiseOsc52 = false) =>
        TryGetOrStart(key, launchFactory, factory, size, palette, scheme, scrollbackLines, out created, advertiseOsc52)
            ?? throw new InvalidOperationException("Terminal launch could not be planned.");

    public TerminalSession? TryGetOrStart(string key, Func<string, TerminalLaunch?> launchFactory, ITerminalConnectionFactory factory, TerminalSize size,
        TerminalPalette palette, ColorScheme scheme, int scrollbackLines, out bool created, bool advertiseOsc52 = false)
    {
        TerminalSession session;
        lock (_gate)
        {
            if (_sessions.TryGetValue(key, out var existing))
            {
                created = false;
                return existing;
            }
            session = new TerminalSession(launchFactory, factory, size, palette, scheme, scrollbackLines, static () => false)
            {
                AdvertiseOsc52 = advertiseOsc52,
            };
            try
            {
                if (!session.TryStart())
                {
                    _ = session.DisposeAsync().AsTask();
                    created = false;
                    return null;
                }
            }
            catch
            {
                _ = session.DisposeAsync().AsTask();
                throw;
            }
            _sessions[key] = session;
            created = true;
        }
        Changed?.Invoke(key);
        return session;
    }

    public TerminalSession? TakeDetached(string key, TerminalSession? only = null)
    {
        TerminalSession? session;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(key, out session) || (only is not null && !ReferenceEquals(session, only)))
            {
                return null;
            }
            _sessions.Remove(key);
        }
        return session;
    }

    public void NotifyChanged(string key) => Changed?.Invoke(key);

    public async Task CloseAsync(string key, TerminalSession? only = null)
    {
        var session = TakeDetached(key, only);
        if (session is null) return;
        try
        {
            NotifyChanged(key);
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    public Task CloseAllAsync() => Task.WhenAll(Keys.Select(key => CloseAsync(key)));

    public async Task<bool> AnyRunningChildAsync()
    {
        TerminalSession[] sessions;
        lock (_gate) sessions = [.. _sessions.Values];
        var checks = await Task.WhenAll(sessions.Select(session => session.HasRunningChildAsync())).ConfigureAwait(false);
        return checks.Any(running => running);
    }
}
