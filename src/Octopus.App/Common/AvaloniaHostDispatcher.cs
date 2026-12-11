using Avalonia;
using Avalonia.Threading;
using Octopus.Runtime;

namespace Octopus.App.Common;

/// <summary>Wires <see cref="HostDispatcher"/> to Avalonia's UI thread when running inside <c>Octopus.App</c>.</summary>
internal sealed class AvaloniaHostDispatcher : IHostDispatcherBackend
{
    public static readonly AvaloniaHostDispatcher Instance = new();

    private AvaloniaHostDispatcher() { }

    public bool CheckAccess() => Application.Current is null || Dispatcher.UIThread.CheckAccess();

    public void Post(Action action)
    {
        if (Application.Current is null)
        {
            action();
            return;
        }
        Dispatcher.UIThread.Post(action);
    }

    public Task InvokeAsync(Action action, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Normal, cancellationToken).GetTask();
    }

    public Task<T> InvokeAsync<T>(Func<T> func)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            return Task.FromResult(func());
        }
        return Dispatcher.UIThread.InvokeAsync(func).GetTask();
    }

    public Task InvokeAsync(Func<Task> func)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            return func();
        }
        return Dispatcher.UIThread.InvokeAsync(func);
    }

    public Task<T> InvokeAsync<T>(Func<Task<T>> func)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            return func();
        }
        return Dispatcher.UIThread.InvokeAsync(func);
    }
}
