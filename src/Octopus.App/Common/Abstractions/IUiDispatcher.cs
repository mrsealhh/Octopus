namespace Octopus.App.Common.Abstractions;

/// <summary>
/// UI-framework-agnostic UI-thread dispatcher abstraction. Decouples services and view models from
/// <c>Avalonia.Threading.Dispatcher</c> so they can run unchanged under Avalonia, AwAUI, or headless tests.
/// </summary>
public interface IUiDispatcher
{
    bool CheckAccess();

    void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal);

    Task InvokeAsync(Action action);

    Task InvokeAsync(Action action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return InvokeAsync(action);
    }

    Task<T> InvokeAsync<T>(Func<T> func);

    Task InvokeAsync(Func<Task> action);

    Task<T> InvokeAsync<T>(Func<Task<T>> action);

    /// <summary>Creates a stopped periodic timer whose callback runs on this dispatcher.</summary>
    IUiTimer CreateTimer(TimeSpan interval, Action onTick, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
        new ThreadPoolUiTimer(this, interval, onTick, priority);
}

/// <summary>Synchronous inline <see cref="IUiDispatcher"/> used when no UI framework host is active.</summary>
public sealed class InlineUiDispatcher : IUiDispatcher
{
    public static readonly InlineUiDispatcher Instance = new();

    private InlineUiDispatcher() { }

    public bool CheckAccess() => true;

    public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(action);
        action();
    }

    public Task InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            action();
            return Task.CompletedTask;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Task.FromException(ex);
        }
    }

    public Task InvokeAsync(Action action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }
        return InvokeAsync(action);
    }

    public Task<T> InvokeAsync<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        try
        {
            return Task.FromResult(func());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Task.FromException<T>(ex);
        }
    }

    public Task InvokeAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Task.FromException(ex);
        }
    }

    public Task<T> InvokeAsync<T>(Func<Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Task.FromException<T>(ex);
        }
    }

    public IUiTimer CreateTimer(TimeSpan interval, Action onTick, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(onTick);
        return new ThreadPoolUiTimer(this, interval, onTick, priority);
    }
}

/// <summary>
/// Ambient bridge to the active <see cref="IUiDispatcher"/>, wired from DI by <c>AppHost</c> and reset across
/// <c>TestApp.Fresh()</c> runs. Allows gradual migration of view models and static helpers before constructor injection
/// is rolled out everywhere.
/// </summary>
public static class UiDispatcher
{
    private static volatile IUiDispatcher? s_current;

    /// <summary>The active UI dispatcher, falling back to <see cref="InlineUiDispatcher.Instance"/> when unconfigured.</summary>
    public static IUiDispatcher Current => s_current ?? InlineUiDispatcher.Instance;

    /// <summary>Configures the active <see cref="IUiDispatcher"/> (pass <c>null</c> to revert to <see cref="InlineUiDispatcher.Instance"/>).</summary>
    public static void Configure(IUiDispatcher? dispatcher) => s_current = dispatcher;

    /// <summary>Clears any configured dispatcher so <see cref="Current"/> returns <see cref="InlineUiDispatcher.Instance"/>.</summary>
    public static void Reset() => s_current = null;

    /// <summary>Temporarily installs <paramref name="dispatcher"/> and restores the previous one on dispose (for isolated unit tests).</summary>
    public static IDisposable UseScope(IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        var previous = Interlocked.Exchange(ref s_current, dispatcher);
        return new Scope(previous);
    }

    /// <summary>Runs <paramref name="action"/> inline if already on the UI thread, otherwise posts it.</summary>
    public static void Run(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(action);
        var dispatcher = Current;
        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.Post(action, priority);
        }
    }

    private sealed class Scope(IUiDispatcher? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            s_current = previous;
        }
    }
}

internal sealed class ThreadPoolUiTimer : IUiTimer
{
    private readonly IUiDispatcher _dispatcher;
    private readonly Action _onTick;
    private readonly UiDispatchPriority _priority;
    private readonly Lock _gate = new();
    private Timer? _timer;
    private TimeSpan _interval;
    private bool _enabled;
    private bool _disposed;

    public ThreadPoolUiTimer(IUiDispatcher dispatcher, TimeSpan interval, Action onTick, UiDispatchPriority priority)
    {
        _dispatcher = dispatcher;
        _interval = interval > TimeSpan.Zero ? interval : TimeSpan.FromMilliseconds(1);
        _onTick = onTick;
        _priority = priority;
    }

    public TimeSpan Interval
    {
        get
        {
            lock (_gate) return _interval;
        }
        set
        {
            var normalized = value > TimeSpan.Zero ? value : TimeSpan.FromMilliseconds(1);
            lock (_gate)
            {
                _interval = normalized;
                if (_enabled && !_disposed)
                {
                    _timer?.Change(_interval, _interval);
                }
            }
        }
    }

    public bool IsEnabled
    {
        get
        {
            lock (_gate) return _enabled && !_disposed;
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _enabled = true;
            _timer ??= new Timer(OnRawTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timer.Change(_interval, _interval);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _enabled = false;
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnRawTick(object? state)
    {
        lock (_gate)
        {
            if (!_enabled || _disposed) return;
        }
        _dispatcher.Post(() =>
        {
            lock (_gate)
            {
                if (!_enabled || _disposed) return;
            }
            _onTick();
        }, _priority);
    }

    public void Dispose()
    {
        Timer? timer;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            timer = _timer;
            _timer = null;
        }
        timer?.Dispose();
    }
}
