using AwAUI.Threading;

namespace Octopus.App.Platform;

/// <summary>AwAUI UI-thread dispatcher adapter wrapping <see cref="IDispatcher"/> with async marshalling helpers.</summary>
public sealed class AwUiDispatcher
{
    private IDispatcher? _dispatcher;

    public AwUiDispatcher(IDispatcher? dispatcher)
    {
        _dispatcher = dispatcher;
    }

    /// <summary>True when backed by a live <see cref="IDispatcher"/>.</summary>
    public bool IsAttached => Volatile.Read(ref _dispatcher) is not null;

    /// <summary>Attaches or swaps the underlying platform <see cref="IDispatcher"/>.</summary>
    public void Attach(IDispatcher? dispatcher) => Volatile.Write(ref _dispatcher, dispatcher);

    /// <summary>Returns true when running on the owning UI thread (or when no dispatcher is bound).</summary>
    public bool CheckAccess() => Volatile.Read(ref _dispatcher)?.CheckAccess() ?? true;

    /// <summary>Queues <paramref name="action"/> on the UI thread.</summary>
    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var dispatcher = Volatile.Read(ref _dispatcher);
        if (dispatcher is null)
        {
            action();
            return;
        }

        dispatcher.Post(action);
    }

    /// <summary>Invokes <paramref name="action"/> on the UI thread, completing immediately if already on it.</summary>
    public Task InvokeAsync(Action action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        var dispatcher = Volatile.Read(ref _dispatcher);
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Post(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return;
            }

            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    /// <summary>Invokes an asynchronous callback on the UI thread and returns its result.</summary>
    public Task<T> InvokeAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        var dispatcher = Volatile.Read(ref _dispatcher);
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            return work();
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Post(async () =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return;
            }

            try
            {
                var result = await work().ConfigureAwait(false);
                tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }
}
