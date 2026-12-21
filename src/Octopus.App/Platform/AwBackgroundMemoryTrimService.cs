using System.Runtime;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Platform;

namespace Octopus.App.Platform;

/// <summary>
/// Reclaims transient startup and background GUI memory for the AwAUI desktop host:
/// <list type="number">
/// <item><description><b>Post-startup compaction</b> (~3 s after window startup): trims non-aggressive renderer caches,
/// runs an off-UI-thread Gen2 LOH-compacting GC, and hints the OS allocator to release freed pages.</description></item>
/// <item><description><b>Background / inactive trim</b> (debounced ~15 s after deactivation, minimization, or hiding to tray):
/// trims renderer caches (<c>aggressive: true</c> when hidden or minimized), compacts Gen2/LOH, and releases native heap pages.</description></item>
/// </list>
/// </summary>
public sealed class AwBackgroundMemoryTrimService : IDisposable
{
    public static readonly TimeSpan DefaultPostStartupCompactionDelay = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultBackgroundTrimDelay = TimeSpan.FromSeconds(15);

    private readonly IMemoryTrimmer _memoryTrimmer;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly TimeSpan _postStartupDelay;
    private readonly TimeSpan _backgroundTrimDelay;
    private readonly Action<bool>? _trimRendererOverride;
    private readonly Action<bool>? _collectAndTrimNativeOverride;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Lock _gate = new();

    private RenderBackend? _renderer;
    private Window? _window;
    private CancellationTokenSource? _pendingTrimCts;
    private int _trimGeneration;
    private int _postStartupScheduled;
    private int _postStartupCompactionCount;
    private int _backgroundTrimCount;
    private volatile bool _isWindowHidden;
    private volatile bool _disposed;

    public AwBackgroundMemoryTrimService(
        IMemoryTrimmer? memoryTrimmer = null,
        AwUiDispatcher? dispatcher = null,
        RenderBackend? renderer = null)
        : this(
            memoryTrimmer,
            dispatcher,
            renderer,
            DefaultPostStartupCompactionDelay,
            DefaultBackgroundTrimDelay,
            trimRenderer: null,
            collectAndTrimNative: null)
    {
    }

    internal AwBackgroundMemoryTrimService(
        IMemoryTrimmer? memoryTrimmer,
        AwUiDispatcher? dispatcher,
        RenderBackend? renderer,
        TimeSpan postStartupDelay,
        TimeSpan backgroundTrimDelay,
        Action<bool>? trimRenderer = null,
        Action<bool>? collectAndTrimNative = null)
    {
        _memoryTrimmer = memoryTrimmer ?? NoMemoryTrimmer.Instance;
        _dispatcher = dispatcher;
        _renderer = renderer;
        _postStartupDelay = postStartupDelay;
        _backgroundTrimDelay = backgroundTrimDelay;
        _trimRendererOverride = trimRenderer;
        _collectAndTrimNativeOverride = collectAndTrimNative;
    }

    internal int PostStartupCompactionCount => Volatile.Read(ref _postStartupCompactionCount);

    internal int BackgroundTrimCount => Volatile.Read(ref _backgroundTrimCount);

    /// <summary>Attaches or replaces the active <see cref="RenderBackend"/> whose GPU/raster caches are trimmed.</summary>
    public void AttachRenderer(RenderBackend? renderer)
    {
        if (_disposed)
        {
            return;
        }

        Volatile.Write(ref _renderer, renderer);
    }

    /// <summary>Subscribes to activation, state, and close events on the primary desktop window.</summary>
    public void AttachWindow(Window? window)
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (ReferenceEquals(_window, window))
            {
                return;
            }

            DetachWindowLocked();
            _window = window;
            if (_window is not null)
            {
                _window.Activated += OnWindowActivated;
                _window.Deactivated += OnWindowDeactivated;
                _window.StateChanged += OnWindowStateChanged;
                _window.Closed += OnWindowClosed;
                _isWindowHidden = !_window.IsVisible;
            }
        }
    }

    /// <summary>
    /// Schedules a single off-UI-thread post-startup compaction (~3 s after window startup) to reclaim
    /// transient startup allocations. Idempotent.
    /// </summary>
    public void SchedulePostStartupCompaction(TimeSpan? delay = null)
    {
        if (_disposed || Interlocked.Exchange(ref _postStartupScheduled, 1) != 0)
        {
            return;
        }

        var wait = delay ?? _postStartupDelay;
        _ = RunPostStartupCompactionAsync(wait);
    }

    /// <summary>Notifies the service that the main window was hidden (e.g. minimized to system tray).</summary>
    public void NotifyWindowHidden()
    {
        if (_disposed)
        {
            return;
        }

        _isWindowHidden = true;
        ScheduleBackgroundTrim(aggressive: true);
    }

    /// <summary>Notifies the service that the main window was restored/shown from the system tray.</summary>
    public void NotifyWindowShown()
    {
        if (_disposed)
        {
            return;
        }

        _isWindowHidden = false;
        CancelPendingBackgroundTrim();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Interlocked.Increment(ref _trimGeneration);

        lock (_gate)
        {
            CancelPendingTrimLocked();
            DetachWindowLocked();
        }

        Volatile.Write(ref _renderer, null);
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }

    private void OnWindowActivated(Window window)
    {
        _ = window;
        _isWindowHidden = false;
        CancelPendingBackgroundTrim();
    }

    private void OnWindowDeactivated(Window window)
    {
        if (_disposed)
        {
            return;
        }

        var aggressive = _isWindowHidden || !window.IsVisible || window.WindowState == WindowState.Minimized;
        ScheduleBackgroundTrim(aggressive);
    }

    private void OnWindowStateChanged(Window window)
    {
        if (_disposed)
        {
            return;
        }

        if (window.WindowState == WindowState.Minimized)
        {
            ScheduleBackgroundTrim(aggressive: true);
        }
        else if (window.IsVisible && window.IsActive)
        {
            _isWindowHidden = false;
            CancelPendingBackgroundTrim();
        }
    }

    private void OnWindowClosed(Window window)
    {
        _ = window;
        CancelPendingBackgroundTrim();
    }

    private void ScheduleBackgroundTrim(bool aggressive)
    {
        if (_disposed)
        {
            return;
        }

        var generation = Interlocked.Increment(ref _trimGeneration);
        CancellationToken token;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            CancelPendingTrimLocked();
            _pendingTrimCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            token = _pendingTrimCts.Token;
        }

        _ = RunBackgroundTrimAsync(generation, aggressive, _backgroundTrimDelay, token);
    }

    private void CancelPendingBackgroundTrim()
    {
        Interlocked.Increment(ref _trimGeneration);
        lock (_gate)
        {
            CancelPendingTrimLocked();
        }
    }

    private void CancelPendingTrimLocked()
    {
        if (_pendingTrimCts is null)
        {
            return;
        }

        _pendingTrimCts.Cancel();
        _pendingTrimCts.Dispose();
        _pendingTrimCts = null;
    }

    private void DetachWindowLocked()
    {
        if (_window is null)
        {
            return;
        }

        _window.Activated -= OnWindowActivated;
        _window.Deactivated -= OnWindowDeactivated;
        _window.StateChanged -= OnWindowStateChanged;
        _window.Closed -= OnWindowClosed;
        _window = null;
    }

    private async Task RunPostStartupCompactionAsync(TimeSpan delay)
    {
        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _disposeCts.Token).ConfigureAwait(false);
            }

            if (_disposed)
            {
                return;
            }

            await TrimRendererAsync(aggressive: false, _disposeCts.Token).ConfigureAwait(false);
            if (_disposed)
            {
                return;
            }

            RunCollectAndTrimNative(includeWindowsWorkingSet: true);
            Interlocked.Increment(ref _postStartupCompactionCount);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // Background memory trimming is best-effort and must never crash the desktop host.
        }
    }

    private async Task RunBackgroundTrimAsync(int expectedGeneration, bool aggressive, TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }

            if (_disposed || cancellationToken.IsCancellationRequested || Volatile.Read(ref _trimGeneration) != expectedGeneration)
            {
                return;
            }

            await TrimRendererAsync(aggressive, cancellationToken).ConfigureAwait(false);
            if (_disposed || cancellationToken.IsCancellationRequested || Volatile.Read(ref _trimGeneration) != expectedGeneration)
            {
                return;
            }

            RunCollectAndTrimNative(includeWindowsWorkingSet: aggressive);
            Interlocked.Increment(ref _backgroundTrimCount);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // Background memory trimming is best-effort and must never crash the desktop host.
        }
    }

    private Task TrimRendererAsync(bool aggressive, CancellationToken cancellationToken)
    {
        if (_trimRendererOverride is not null)
        {
            _trimRendererOverride(aggressive);
            return Task.CompletedTask;
        }

        var renderer = Volatile.Read(ref _renderer);
        if (renderer is null)
        {
            return Task.CompletedTask;
        }

        if (_dispatcher is not null && _dispatcher.IsAttached && !_dispatcher.CheckAccess())
        {
            return _dispatcher.InvokeAsync(
                () =>
                {
                    if (!_disposed)
                    {
                        Volatile.Read(ref _renderer)?.TrimMemory(aggressive);
                    }
                },
                cancellationToken);
        }

        renderer.TrimMemory(aggressive);
        return Task.CompletedTask;
    }

    private void RunCollectAndTrimNative(bool includeWindowsWorkingSet)
    {
        if (_collectAndTrimNativeOverride is not null)
        {
            _collectAndTrimNativeOverride(includeWindowsWorkingSet);
            return;
        }

        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);

        // On Windows, TrimProcessMemory() evicts the entire working set via SetProcessWorkingSetSizeEx(-1, -1);
        // keep that for hidden/minimized or post-startup compaction while still running malloc relief on macOS/Linux.
        if (includeWindowsWorkingSet || !OperatingSystem.IsWindows())
        {
            _memoryTrimmer.TrimProcessMemory();
        }
    }
}
