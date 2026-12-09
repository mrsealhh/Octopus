namespace Octopus.App.Preview;

/// <summary>
/// Coordinates native WebView airspace suppression across the application window.
/// Because native OS WebView controls (e.g. macOS <c>WKWebView</c>) render in a separate native child surface
/// above Avalonia's Skia canvas, any active Avalonia overlay (modal dialogs, QuickJump, Settings, popovers,
/// context menus, or dock drag gestures) acquires suppression here so <see cref="WebViewHost"/> hides its
/// native view until the overlay closes.
/// </summary>
public sealed class WebViewAirspaceCoordinator
{
    private readonly object _gate = new();
    private readonly HashSet<string> _activeKeys = new(StringComparer.Ordinal);
    private int _leaseCount;

    /// <summary>True while at least one Avalonia overlay requires native WebViews to hide.</summary>
    public bool IsSuppressed
    {
        get
        {
            lock (_gate)
            {
                return _leaseCount > 0 || _activeKeys.Count > 0;
            }
        }
    }

    /// <summary>Raised whenever <see cref="IsSuppressed"/> transitions between true and false.</summary>
    public event EventHandler<bool>? SuppressionChanged;

    /// <summary>Sets or clears a named overlay suppression flag (idempotent).</summary>
    public void SetActive(string key, bool active)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        bool? transitioned = null;
        lock (_gate)
        {
            var before = _leaseCount > 0 || _activeKeys.Count > 0;
            if (active)
            {
                _activeKeys.Add(key);
            }
            else
            {
                _activeKeys.Remove(key);
            }
            var after = _leaseCount > 0 || _activeKeys.Count > 0;
            if (before != after)
            {
                transitioned = after;
            }
        }

        if (transitioned.HasValue)
        {
            SuppressionChanged?.Invoke(this, transitioned.Value);
        }
    }

    /// <summary>Acquires a scoped airspace suppression lease until the returned handle is disposed.</summary>
    public IDisposable Suppress(string reason)
    {
        _ = reason;
        bool? transitioned = null;
        lock (_gate)
        {
            var before = _leaseCount > 0 || _activeKeys.Count > 0;
            _leaseCount++;
            var after = _leaseCount > 0 || _activeKeys.Count > 0;
            if (before != after)
            {
                transitioned = after;
            }
        }

        if (transitioned.HasValue)
        {
            SuppressionChanged?.Invoke(this, transitioned.Value);
        }

        return new Lease(this);
    }

    private void ReleaseLease()
    {
        bool? transitioned = null;
        lock (_gate)
        {
            var before = _leaseCount > 0 || _activeKeys.Count > 0;
            if (_leaseCount > 0)
            {
                _leaseCount--;
            }
            var after = _leaseCount > 0 || _activeKeys.Count > 0;
            if (before != after)
            {
                transitioned = after;
            }
        }

        if (transitioned.HasValue)
        {
            SuppressionChanged?.Invoke(this, transitioned.Value);
        }
    }

    private sealed class Lease(WebViewAirspaceCoordinator owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseLease();
            }
        }
    }
}
