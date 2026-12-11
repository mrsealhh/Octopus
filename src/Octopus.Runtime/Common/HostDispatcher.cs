namespace Octopus.Runtime;

/// <summary>
/// Zero-overhead dispatch seam shared by <c>Octopus.Runtime</c> and <c>Octopus.App</c>.
/// In headless hosts (<c>Octopus.Host</c>, <c>Octopus.Cli</c>, unit tests), actions execute inline without thread-hop
/// or queue allocation. Desktop <c>Octopus.App</c> wires <see cref="Configure"/> to Avalonia's UI thread dispatcher.
/// </summary>
public static class HostDispatcher
{
    private static volatile IHostDispatcherBackend? s_backend;

    /// <summary>Configures a UI-thread dispatcher backend (called once by <c>Octopus.App</c>).</summary>
    public static void Configure(IHostDispatcherBackend? backend) => s_backend = backend;

    /// <summary>True when executing on the configured dispatcher thread (always true in headless mode).</summary>
    public static bool CheckAccess() => s_backend?.CheckAccess() ?? true;

    /// <summary>Runs <paramref name="action"/> inline when already on the target thread (or headless), else posts it.</summary>
    public static void Run(Action action)
    {
        var backend = s_backend;
        if (backend is null || backend.CheckAccess())
        {
            action();
            return;
        }
        backend.Post(action);
    }

    /// <summary>Posts <paramref name="action"/> asynchronously on the configured backend, or runs it inline when headless.</summary>
    public static void Post(Action action)
    {
        var backend = s_backend;
        if (backend is null)
        {
            action();
            return;
        }
        backend.Post(action);
    }

    /// <summary>Invokes <paramref name="action"/> on the target thread (inline &amp; allocation-free when headless).</summary>
    public static Task InvokeAsync(Action action, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var backend = s_backend;
        if (backend is null || backend.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return backend.InvokeAsync(action, cancellationToken);
    }

    /// <summary>Invokes <paramref name="func"/> on the target thread (inline &amp; minimal-allocation when headless).</summary>
    public static Task<T> InvokeAsync<T>(Func<T> func)
    {
        var backend = s_backend;
        if (backend is null || backend.CheckAccess())
        {
            return Task.FromResult(func());
        }
        return backend.InvokeAsync(func);
    }

    /// <summary>Invokes an async callback on the target thread (inline when headless).</summary>
    public static Task InvokeAsync(Func<Task> func)
    {
        var backend = s_backend;
        if (backend is null || backend.CheckAccess())
        {
            return func();
        }
        return backend.InvokeAsync(func);
    }

    /// <summary>Invokes an async callback returning <typeparamref name="T"/> on the target thread (inline when headless).</summary>
    public static Task<T> InvokeAsync<T>(Func<Task<T>> func)
    {
        var backend = s_backend;
        if (backend is null || backend.CheckAccess())
        {
            return func();
        }
        return backend.InvokeAsync(func);
    }

    /// <summary>
    /// Starts a lightweight <see cref="PeriodicTimer"/> loop that executes <paramref name="onTick"/> on the target
    /// dispatcher context without requiring Avalonia's <c>DispatcherTimer</c>. Dispose the returned handle to stop.
    /// </summary>
    public static IDisposable StartPeriodic(TimeSpan interval, Func<Task> onTick, TimeProvider? timeProvider = null)
    {
        return new PeriodicHostTimer(interval, onTick, timeProvider ?? TimeProvider.System);
    }

    /// <summary>Synchronous overload of <see cref="StartPeriodic(TimeSpan, Func{Task}, TimeProvider?)"/>.</summary>
    public static IDisposable StartPeriodic(TimeSpan interval, Action onTick, TimeProvider? timeProvider = null) =>
        new PeriodicHostTimer(
            interval,
            () =>
            {
                onTick();
                return Task.CompletedTask;
            },
            timeProvider ?? TimeProvider.System);

    private sealed class PeriodicHostTimer : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly PeriodicTimer _timer;

        public PeriodicHostTimer(TimeSpan interval, Func<Task> onTick, TimeProvider timeProvider)
        {
            _timer = new PeriodicTimer(interval, timeProvider);
            _ = RunLoopAsync(onTick);
        }

        private async Task RunLoopAsync(Func<Task> onTick)
        {
            try
            {
                while (await _timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        await InvokeAsync(onTick).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // Background periodic loops must survive transient tick errors.
                        Console.Error.WriteLine($"[octopus-runtime] periodic tick failed: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _timer.Dispose();
            }
        }

        public void Dispose()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            _cts.Dispose();
        }
    }
}

/// <summary>Optional UI-thread marshalling backend installed by <c>Octopus.App</c>.</summary>
public interface IHostDispatcherBackend
{
    bool CheckAccess();
    void Post(Action action);
    Task InvokeAsync(Action action, CancellationToken cancellationToken = default);
    Task<T> InvokeAsync<T>(Func<T> func);
    Task InvokeAsync(Func<Task> func);
    Task<T> InvokeAsync<T>(Func<Task<T>> func);
}
