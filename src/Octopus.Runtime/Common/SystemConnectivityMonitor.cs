using System.Net.NetworkInformation;

namespace Octopus.Runtime;

/// <summary>
/// Lightweight OS network-path and sleep/wake monitor shared by remote host and client runtimes.
/// Stays completely idle (no OS hooks, no timer, no CTS) until <see cref="EnsureStarted"/> is called.
/// </summary>
public sealed class SystemConnectivityMonitor : IDisposable
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _lifecycle;
    private long _lastEventTick;
    private int _started;
    private int _disposed;

    /// <summary>Raised when an OS network change or system wake jump is observed (argument is the diagnostic reason).</summary>
    public event Action<string>? ConnectivityChanged;

    /// <summary>Starts OS network notifications and the 15-second wake watchdog once. Safe to call repeatedly.</summary>
    public void EnsureStarted()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.Exchange(ref _started, 1) != 0) return;

        CancellationToken token;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                Volatile.Write(ref _started, 0);
                return;
            }
            _lifecycle = new CancellationTokenSource();
            token = _lifecycle.Token;
        }

        try
        {
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or NotSupportedException)
        {
        }
        _ = Task.Run(() => WakeWatchdogLoopAsync(token));
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => OnConnectivityEvent("network-address-changed");

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable) OnConnectivityEvent("network-available");
    }

    private async Task WakeWatchdogLoopAsync(CancellationToken token)
    {
        // Detects system sleep/wake across macOS, Windows, and Linux without OS-specific power APIs:
        // when wall-clock advances far ahead of the 15s timer tick, the machine just woke from sleep.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        var lastUtc = DateTimeOffset.UtcNow;
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var now = DateTimeOffset.UtcNow;
                var delta = now - lastUtc;
                lastUtc = now;
                if (delta > TimeSpan.FromSeconds(45))
                {
                    OnConnectivityEvent($"system-wake-jump:{delta.TotalSeconds:0}s");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void OnConnectivityEvent(string reason)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var now = Environment.TickCount64;
        var prev = Volatile.Read(ref _lastEventTick);
        if (now - prev < 500 || Interlocked.CompareExchange(ref _lastEventTick, now, prev) != prev)
        {
            return;
        }

        var handlers = ConnectivityChanged;
        if (handlers is null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(reason);
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        CancellationTokenSource? lifecycle;
        lock (_gate)
        {
            lifecycle = _lifecycle;
            _lifecycle = null;
        }
        if (lifecycle is not null)
        {
            lifecycle.Cancel();
            lifecycle.Dispose();
        }
        if (Interlocked.Exchange(ref _started, 0) == 1)
        {
            try
            {
                NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            }
            catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or NotSupportedException)
            {
            }
        }
    }
}
