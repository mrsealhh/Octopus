using Octopus.App.Platform;
using Octopus.App.Common.Abstractions;
using Octopus.Runtime;

namespace Octopus.App.Composition;

/// <summary>
/// Bridges AwAUI's <see cref="AwUiDispatcher"/> to both <see cref="IUiDispatcher"/> and
/// <see cref="IHostDispatcherBackend"/> so runtime services and UI components share one UI-thread marshalling path.
/// </summary>
internal sealed class AwHostDispatcherAdapter : IUiDispatcher, IHostDispatcherBackend
{
    private readonly AwUiDispatcher _dispatcher;

    public AwHostDispatcherAdapter(AwUiDispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public bool CheckAccess() => _dispatcher.CheckAccess();

    public void Post(Action action) => _dispatcher.Post(action);

    public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
        _dispatcher.Post(action);

    public Task InvokeAsync(Action action) => _dispatcher.InvokeAsync(action);

    public Task InvokeAsync(Action action, CancellationToken cancellationToken = default) =>
        _dispatcher.InvokeAsync(action, cancellationToken);

    public Task<T> InvokeAsync<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        return _dispatcher.InvokeAsync(() => Task.FromResult(func()));
    }

    public Task InvokeAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return _dispatcher.InvokeAsync(async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        });
    }

    public Task<T> InvokeAsync<T>(Func<Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return _dispatcher.InvokeAsync(action);
    }
}
