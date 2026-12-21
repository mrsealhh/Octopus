using AwAUI.UI;

namespace Octopus.App.Common;

public enum AwToastSeverity
{
    Info,
    Success,
    Warning,
    Error,
}

public sealed record AwToastItem(
    string Id,
    string Title,
    string Message,
    AwToastSeverity Severity = AwToastSeverity.Info,
    string? ActionLabel = null,
    Action? ActionCallback = null,
    int AutoDismissMs = AwToastService.DefaultAutoDismissMs,
    Node? PluginBody = null);

/// <summary>
/// Thread-safe in-app toast queue for <see cref="Shell.OctopusAwShell"/>: manages up to
/// <see cref="MaxVisibleToasts"/> visible toasts with optional auto-dismiss timers, action buttons,
/// and declarative plugin toast bodies.
/// </summary>
public sealed class AwToastService : IDisposable
{
    public const int MaxVisibleToasts = 5;
    public const int DefaultAutoDismissMs = 5_000;

    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly List<AwToastItem> _items = [];
    private readonly Dictionary<string, ITimer> _timers = new(StringComparer.Ordinal);
    private bool _disposed;

    public AwToastService(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public event EventHandler? Changed;

    public IReadOnlyList<AwToastItem> Items
    {
        get
        {
            lock (_gate)
            {
                return _items.ToArray();
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _items.Count;
            }
        }
    }

    public string Show(
        string message,
        string? title = null,
        AwToastSeverity severity = AwToastSeverity.Info,
        string? actionLabel = null,
        Action? actionCallback = null,
        int autoDismissMs = DefaultAutoDismissMs,
        string? id = null)
    {
        var toastId = !string.IsNullOrWhiteSpace(id) ? id.Trim() : "toast-" + Guid.NewGuid().ToString("N")[..12];
        var item = new AwToastItem(
            Id: toastId,
            Title: title ?? string.Empty,
            Message: message ?? string.Empty,
            Severity: severity,
            ActionLabel: string.IsNullOrWhiteSpace(actionLabel) ? null : actionLabel,
            ActionCallback: actionCallback,
            AutoDismissMs: Math.Max(0, autoDismissMs),
            PluginBody: null);

        AddOrReplace(item);
        return toastId;
    }

    public string ShowPluginToast(
        Node pluginBody,
        string? id = null,
        string? title = null,
        string? message = null,
        AwToastSeverity severity = AwToastSeverity.Info,
        int autoDismissMs = DefaultAutoDismissMs)
    {
        ArgumentNullException.ThrowIfNull(pluginBody);
        var toastId = !string.IsNullOrWhiteSpace(id) ? id.Trim() : "plugin-toast-" + Guid.NewGuid().ToString("N")[..12];
        var item = new AwToastItem(
            Id: toastId,
            Title: title ?? string.Empty,
            Message: message ?? string.Empty,
            Severity: severity,
            ActionLabel: null,
            ActionCallback: null,
            AutoDismissMs: Math.Max(0, autoDismissMs),
            PluginBody: pluginBody);

        AddOrReplace(item);
        return toastId;
    }

    public bool Dismiss(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        ITimer? removedTimer = null;
        var removed = false;
        lock (_gate)
        {
            var idx = _items.FindIndex(t => string.Equals(t.Id, id, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _items.RemoveAt(idx);
                removed = true;
            }

            if (_timers.Remove(id, out var timer))
            {
                removedTimer = timer;
            }
        }

        removedTimer?.Dispose();
        if (removed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return removed;
    }

    public void Clear()
    {
        List<ITimer>? timersToDispose = null;
        var hadItems = false;
        lock (_gate)
        {
            hadItems = _items.Count > 0;
            _items.Clear();
            if (_timers.Count > 0)
            {
                timersToDispose = [.. _timers.Values];
                _timers.Clear();
            }
        }

        if (timersToDispose is not null)
        {
            foreach (var timer in timersToDispose)
            {
                timer.Dispose();
            }
        }

        if (hadItems)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        List<ITimer>? timersToDispose = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _items.Clear();
            if (_timers.Count > 0)
            {
                timersToDispose = [.. _timers.Values];
                _timers.Clear();
            }
        }

        if (timersToDispose is not null)
        {
            foreach (var timer in timersToDispose)
            {
                timer.Dispose();
            }
        }
    }

    private void AddOrReplace(AwToastItem item)
    {
        List<ITimer>? timersToDispose = null;
        var changed = false;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var existingIndex = _items.FindIndex(t => string.Equals(t.Id, item.Id, StringComparison.Ordinal));
            if (existingIndex >= 0)
            {
                _items.RemoveAt(existingIndex);
            }

            if (_timers.Remove(item.Id, out var existingTimer))
            {
                timersToDispose ??= [];
                timersToDispose.Add(existingTimer);
            }

            _items.Add(item);

            while (_items.Count > MaxVisibleToasts)
            {
                var evicted = _items[0];
                _items.RemoveAt(0);
                if (_timers.Remove(evicted.Id, out var evictedTimer))
                {
                    timersToDispose ??= [];
                    timersToDispose.Add(evictedTimer);
                }
            }

            if (item.AutoDismissMs > 0)
            {
                var timer = _timeProvider.CreateTimer(
                    static state =>
                    {
                        if (state is TimerState context)
                        {
                            context.Service.Dismiss(context.ToastId);
                        }
                    },
                    new TimerState(this, item.Id),
                    TimeSpan.FromMilliseconds(item.AutoDismissMs),
                    Timeout.InfiniteTimeSpan);
                _timers[item.Id] = timer;
            }

            changed = true;
        }

        if (timersToDispose is not null)
        {
            foreach (var timer in timersToDispose)
            {
                timer.Dispose();
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed record TimerState(AwToastService Service, string ToastId);
}
