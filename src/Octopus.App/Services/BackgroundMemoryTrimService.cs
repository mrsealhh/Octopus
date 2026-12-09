using System.Diagnostics;
using System.Runtime;
using Avalonia.Threading;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.FileSystem;
using Octopus.Platform;
using SkiaSharp;

namespace Octopus.App.Services;

/// <summary>
/// Reclaims transient GUI memory while the desktop window is hidden in the system tray/minimized or after
/// background agent views are evicted:
/// <list type="number">
/// <item><description><b>Light trim</b> (default 20 s hidden): clears the L1 Markdown bitmap RAM cache (L2 disk cache stays intact), clears decoded terminal inline-image bitmaps, detaches inactive projects' and hidden tabs' Agent GUI views while keeping the single active front view warm for instant wake, trims off-screen resident dock layouts, unrealizes inactive <see cref="Common.DeferredContent"/> panels, trims non-current explorer LRU caches, purges Skia's GPU resource cache, and runs an off-UI-thread Gen2 GC + safe native allocator trim.</description></item>
/// <item><description><b>Deep trim</b> (default 3 min hidden): also detaches active Agent GUI views, releases clean unmodified file tabs back to deferred placeholders, detaches all resident layouts, clears all explorer and workspace file-index caches, purges Skia's font cache, runs an off-UI-thread LOH-compacting Gen2 GC, and hints the OS allocator/working set to release freed pages.</description></item>
/// <item><description><b>Post-detach foreground compaction</b>: when cross-project LRU eviction, close/release, or idle timers detach an off-screen Agent GUI view in the foreground, schedules a debounced non-blocking background Gen2 GC so dead visual trees do not accumulate on large-RAM hosts without freezing the foreground UI or evicting the active working set.</description></item>
/// </list>
/// Restoring the window cancels all pending trim timers and re-hydrates active panes immediately.
/// </summary>
public sealed class BackgroundMemoryTrimService : IDisposable
{
    public static readonly TimeSpan DefaultLightTrimDelay = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan DefaultDeepTrimDelay = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan DefaultPostStartupCompactionDelay = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultPostDetachCompactionDelay = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan DefaultPostDetachCompactionCooldown = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultInactiveTrimDelay = TimeSpan.FromSeconds(60);

    private readonly WorkspaceViewModel _workspace;
    private readonly ITabContentRegistry _tabs;
    private readonly MarkdownImageCacheService? _markdownImages;
    private readonly IWorkspaceFileIndex _fileIndex;
    private readonly IMemoryTrimmer _memoryTrimmer;
    private readonly TimeSpan _lightTrimDelay;
    private readonly TimeSpan _deepTrimDelay;
    private readonly TimeSpan _postDetachDelay;
    private readonly TimeSpan _postDetachCooldown;
    private readonly TimeSpan _inactiveTrimDelay;
    private readonly Action<bool> _purgeSkia;
    private readonly Action _collectAndTrimNative;
    private readonly Action _collectAndTrimNativeLight;
    private readonly Action _collectBackground;

    private ShellView? _shellView;
    private DispatcherTimer? _timer;
    private TrimStage? _pendingStage;
    private DispatcherTimer? _inactiveTimer;
    private volatile bool _isWindowVisible = true;
    private volatile bool _isWindowActive = true;
    private int _visibilityGeneration;
    private int _activeGeneration;
    private int _postStartupCompactionScheduled;
    private int _postDetachGeneration;
    private long _lastPostDetachTimestamp;
    private int _postDetachCompactionCount;
    private bool _suppressPostDetachCompaction;
    private volatile bool _disposed;

    public BackgroundMemoryTrimService(
        WorkspaceViewModel workspace,
        ITabContentRegistry tabs,
        MarkdownImageCacheService? markdownImages = null,
        IWorkspaceFileIndex? fileIndex = null,
        IMemoryTrimmer? memoryTrimmer = null)
        : this(
            workspace,
            tabs,
            markdownImages,
            fileIndex,
            memoryTrimmer,
            DefaultLightTrimDelay,
            DefaultDeepTrimDelay,
            purgeSkia: null,
            collectAndTrimNative: null)
    {
    }

    internal BackgroundMemoryTrimService(
        WorkspaceViewModel workspace,
        ITabContentRegistry tabs,
        MarkdownImageCacheService? markdownImages,
        IWorkspaceFileIndex? fileIndex,
        IMemoryTrimmer? memoryTrimmer,
        TimeSpan lightTrimDelay,
        TimeSpan deepTrimDelay,
        Action<bool>? purgeSkia = null,
        Action? collectAndTrimNative = null,
        Action? collectAndTrimNativeLight = null,
        Action? collectBackground = null,
        TimeSpan? postDetachDelay = null,
        TimeSpan? postDetachCooldown = null,
        TimeSpan? inactiveTrimDelay = null)
    {
        _workspace = workspace;
        _tabs = tabs;
        _markdownImages = markdownImages;
        _fileIndex = fileIndex ?? WorkspaceFileIndex.Shared;
        _memoryTrimmer = memoryTrimmer ?? NoMemoryTrimmer.Instance;
        _lightTrimDelay = lightTrimDelay;
        _deepTrimDelay = deepTrimDelay;
        _postDetachDelay = postDetachDelay ?? DefaultPostDetachCompactionDelay;
        _postDetachCooldown = postDetachCooldown ?? DefaultPostDetachCompactionCooldown;
        _inactiveTrimDelay = inactiveTrimDelay ?? DefaultInactiveTrimDelay;
        _purgeSkia = purgeSkia ?? DefaultPurgeSkia;
        _collectAndTrimNative = collectAndTrimNative ?? DefaultCollectAndTrimNative;
        _collectAndTrimNativeLight = collectAndTrimNativeLight ?? collectAndTrimNative ?? DefaultCollectAndTrimNativeLight;
        _collectBackground = collectBackground ?? DefaultCollectBackground;
        // Subscribe to ViewReleased rather than both ViewReleased and ForegroundAgentViewDetached:
        // every dock detach already goes through TabContentRegistry.Detach, so listening to both
        // would double-schedule post-detach compaction on every single view detach.
        _tabs.ViewReleased += OnTabViewReleased;
    }

    internal bool IsWindowVisible => _isWindowVisible;
    internal bool IsWindowActive => _isWindowActive;
    internal int LightTrimCount { get; private set; }
    internal int DeepTrimCount { get; private set; }
    internal int PostStartupCompactionCount { get; private set; }
    internal int PostDetachCompactionCount => Volatile.Read(ref _postDetachCompactionCount);
    internal int InactiveTrimCount { get; private set; }

    internal void AttachShellView(ShellView? view) => _shellView = view;

    /// <summary>
    /// Schedules a single off-UI-thread compacting GC + OS working-set trim once initial startup work (such as the
    /// agent scan) settles, reclaiming transient startup allocations without detaching visible UI. Idempotent.
    /// </summary>
    public void SchedulePostStartupCompaction(TimeSpan? delay = null)
    {
        if (_disposed || Interlocked.Exchange(ref _postStartupCompactionScheduled, 1) != 0)
        {
            return;
        }
        var wait = delay ?? DefaultPostStartupCompactionDelay;
        _ = RunPostStartupCompactionAsync(wait);
    }

    internal async Task RunPostStartupCompactionAsync(TimeSpan delay)
    {
        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay).ConfigureAwait(false);
            }
            if (_disposed) return;
            StartupTrace.Log("memory-trim:post-startup:begin");
            _collectAndTrimNative();
            PostStartupCompactionCount++;
            StartupTrace.Log("memory-trim:post-startup:end");
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("memory-trim:post-startup:error", ex);
        }
    }

    /// <summary>Updates window visibility and schedules or cancels background memory trimming.</summary>
    public void NotifyWindowVisible(bool visible)
    {
        if (_disposed || _isWindowVisible == visible)
        {
            return;
        }
        _isWindowVisible = visible;
        Interlocked.Increment(ref _visibilityGeneration);
        StopTimer();

        if (visible)
        {
            _shellView?.CancelPendingSkiaGpuPurge();
            _shellView?.RestoreFromBackground();
            _workspace.SetWindowVisible(true);
            if (!_isWindowActive)
            {
                ScheduleInactiveTrim(_inactiveTrimDelay);
            }
            return;
        }

        StopInactiveTimer();
        _workspace.SetWindowVisible(false);
        ScheduleStage(new LightTrimStage(), _lightTrimDelay);
    }

    /// <summary>Updates keyboard-focus activation independently of visibility and arms or cancels the visible-window idle trim.</summary>
    public void NotifyWindowActive(bool active)
    {
        if (_disposed || _isWindowActive == active)
        {
            return;
        }
        _isWindowActive = active;
        Interlocked.Increment(ref _activeGeneration);
        var hadPendingInactiveTimer = _inactiveTimer is not null;
        StopInactiveTimer();
        if (active)
        {
            _shellView?.CancelPendingSkiaGpuPurge();
        }
        if (!active && _isWindowVisible)
        {
            StartupTrace.Log("memory-trim:inactive:armed", $"delayMs={(int)_inactiveTrimDelay.TotalMilliseconds}");
            ScheduleInactiveTrim(_inactiveTrimDelay);
        }
        else if (active && hadPendingInactiveTimer)
        {
            StartupTrace.Log("memory-trim:inactive:cancelled");
        }
    }

    /// <summary>Executes the visible-but-inactive trim immediately for tests and diagnostics.</summary>
    internal void RunInactiveTrimNow(bool runCompactionSynchronously = false)
    {
        if (_disposed || !_isWindowVisible || _isWindowActive) return;
        StopInactiveTimer();
        ExecuteInactiveTrim(runCompactionSynchronously);
    }

    /// <summary>
    /// Schedules a debounced non-blocking background Gen2 GC after a foreground tab view is detached or released
    /// so dead visual trees do not pile up in Gen2 on large-RAM hosts.
    /// </summary>
    public void SchedulePostDetachCompaction(TimeSpan? delay = null)
    {
        if (_disposed || !_isWindowVisible || _suppressPostDetachCompaction)
        {
            return;
        }
        var wait = delay ?? _postDetachDelay;
        var generation = Interlocked.Increment(ref _postDetachGeneration);
        _ = RunPostDetachCompactionAsync(generation, wait);
    }

    private void OnTabViewReleased() => SchedulePostDetachCompaction();

    private async Task RunPostDetachCompactionAsync(int generation, TimeSpan delay)
    {
        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay).ConfigureAwait(false);
            }
            if (_disposed || !_isWindowVisible || Volatile.Read(ref _postDetachGeneration) != generation)
            {
                return;
            }
            var now = Stopwatch.GetTimestamp();
            var last = Interlocked.Read(ref _lastPostDetachTimestamp);
            if (last != 0 && Stopwatch.GetElapsedTime(last, now) < _postDetachCooldown)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _lastPostDetachTimestamp, now, last) != last)
            {
                return;
            }
            StartupTrace.Log("memory-trim:post-detach:begin");
            var sw = Stopwatch.StartNew();
            _collectBackground();
            Interlocked.Increment(ref _postDetachCompactionCount);
            StartupTrace.Log("memory-trim:post-detach:end", $"ms={sw.ElapsedMilliseconds}");
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("memory-trim:post-detach:error", ex);
        }
    }

    /// <summary>Executes Stage 1 (light background trim) immediately if the window is currently hidden.</summary>
    internal void RunLightTrimNow(bool runCompactionSynchronously = false)
    {
        if (_disposed || _isWindowVisible) return;
        StopTimer();
        ExecuteLightTrim(runCompactionSynchronously);
        if (!_disposed && !_isWindowVisible)
        {
            ScheduleStage(new DeepTrimStage(), _deepTrimDelay);
        }
    }

    /// <summary>Executes Stage 2 (deep background trim) immediately if the window is currently hidden.</summary>
    internal void RunDeepTrimNow(bool runCompactionSynchronously = false)
    {
        if (_disposed || _isWindowVisible) return;
        StopTimer();
        ExecuteDeepTrim(runCompactionSynchronously);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tabs.ViewReleased -= OnTabViewReleased;
        Interlocked.Increment(ref _visibilityGeneration);
        Interlocked.Increment(ref _activeGeneration);
        Interlocked.Increment(ref _postDetachGeneration);
        StopTimer();
        StopInactiveTimer();
        _shellView = null;
    }

    private void ScheduleInactiveTrim(TimeSpan delay)
    {
        if (_disposed || !_isWindowVisible || _isWindowActive) return;
        if (delay <= TimeSpan.Zero)
        {
            ExecuteInactiveTrim(runCompactionSynchronously: false);
            return;
        }
        if (_inactiveTimer is null)
        {
            _inactiveTimer = new DispatcherTimer();
            _inactiveTimer.Tick += OnInactiveTimerTick;
        }
        _inactiveTimer.Stop();
        _inactiveTimer.Interval = delay;
        _inactiveTimer.Start();
    }

    private void StopInactiveTimer()
    {
        if (_inactiveTimer is null) return;
        _inactiveTimer.Stop();
        _inactiveTimer.Tick -= OnInactiveTimerTick;
        _inactiveTimer = null;
    }

    private void OnInactiveTimerTick(object? sender, EventArgs e)
    {
        StopInactiveTimer();
        if (_disposed || !_isWindowVisible || _isWindowActive) return;
        ExecuteInactiveTrim(runCompactionSynchronously: false);
    }

    private void ScheduleStage(TrimStage stage, TimeSpan delay)
    {
        if (_disposed || _isWindowVisible) return;
        _pendingStage = stage;
        if (delay <= TimeSpan.Zero)
        {
            OnTimerTick(null, EventArgs.Empty);
            return;
        }
        if (_timer is null)
        {
            _timer = new DispatcherTimer();
            _timer.Tick += OnTimerTick;
        }
        _timer.Stop();
        _timer.Interval = delay;
        _timer.Start();
    }

    private void StopTimer()
    {
        _pendingStage = null;
        if (_timer is null) return;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        _timer = null;
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        var stage = _pendingStage;
        StopTimer();
        if (_disposed || _isWindowVisible) return;

        switch (stage)
        {
            case LightTrimStage:
                ExecuteLightTrim(runCompactionSynchronously: false);
                if (!_disposed && !_isWindowVisible)
                {
                    ScheduleStage(new DeepTrimStage(), _deepTrimDelay);
                }
                break;
            case DeepTrimStage:
                ExecuteDeepTrim(runCompactionSynchronously: false);
                break;
        }
    }

    private void ExecuteInactiveTrim(bool runCompactionSynchronously)
    {
        var generation = Volatile.Read(ref _activeGeneration);
        StartupTrace.Log("memory-trim:inactive:begin");
        try
        {
            _markdownImages?.ClearMemoryCache();
            int detached;
            _suppressPostDetachCompaction = true;
            try
            {
                // Detach inactive background tabs FIRST so TrimVisualCaches() trims only detached/background tabs
                // and never collapses or truncates currently visible active tabs.
                detached = _workspace.TrimInactiveForIdle();
            }
            finally
            {
                _suppressPostDetachCompaction = false;
            }
            _tabs.TrimVisualCaches();
            // Inactive trim runs compaction below; cancel any redundant post-detach compaction.
            Interlocked.Increment(ref _postDetachGeneration);
            Interlocked.Exchange(ref _lastPostDetachTimestamp, Stopwatch.GetTimestamp());
            _shellView?.TrimForBackground(deep: false);
            _fileIndex.Trim(keepRoot: _workspace.CurrentProjectPath);
            _purgeSkia(false);
            InactiveTrimCount++;
            StartupTrace.Log("memory-trim:inactive:ui-end", $"detached={detached}");
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("memory-trim:inactive:error", ex);
            return;
        }

        if (runCompactionSynchronously)
        {
            RunInactiveCompactionIfStillInactive(generation);
        }
        else
        {
            _ = Task.Run(() => RunInactiveCompactionIfStillInactive(generation));
        }
    }

    private void RunInactiveCompactionIfStillInactive(int expectedGeneration)
    {
        if (_disposed
            || !_isWindowVisible
            || _isWindowActive
            || Volatile.Read(ref _activeGeneration) != expectedGeneration)
        {
            return;
        }
        try
        {
            StartupTrace.Log("memory-trim:inactive-gc:begin");
            var sw = Stopwatch.StartNew();
            _collectAndTrimNativeLight();
            StartupTrace.Log("memory-trim:inactive-gc:end", $"ms={sw.ElapsedMilliseconds}");
            if (!_disposed && _isWindowVisible && !_isWindowActive
                && Volatile.Read(ref _activeGeneration) == expectedGeneration)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_disposed && _isWindowVisible && !_isWindowActive
                        && Volatile.Read(ref _activeGeneration) == expectedGeneration)
                    {
                        _purgeSkia(false);
                    }
                });
            }
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("memory-trim:inactive-gc:error", ex);
        }
    }

    private void ExecuteLightTrim(bool runCompactionSynchronously)
    {
        var generation = Volatile.Read(ref _visibilityGeneration);
        StartupTrace.Log("memory-trim:light:begin");
        try
        {
            _markdownImages?.ClearMemoryCache();
            var detached = _workspace.TrimForBackground(includeCleanFiles: false, includeActiveAgentViews: false);
            _tabs.TrimVisualCaches();
            _shellView?.TrimForBackground(deep: false);
            _purgeSkia(false);
            LightTrimCount++;
            StartupTrace.Log("memory-trim:light:ui-end", $"detached={detached}");
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("memory-trim:light:error", ex);
            return;
        }

        if (runCompactionSynchronously)
        {
            RunLightCompactionIfStillHidden(generation);
        }
        else
        {
            _ = Task.Run(() => RunLightCompactionIfStillHidden(generation));
        }
    }

    private void ExecuteDeepTrim(bool runCompactionSynchronously)
    {
        var generation = Volatile.Read(ref _visibilityGeneration);
        StartupTrace.Log("memory-trim:deep:begin");
        try
        {
            _markdownImages?.ClearMemoryCache();
            var detached = _workspace.TrimForBackground(includeCleanFiles: true, includeActiveAgentViews: true);
            _tabs.TrimVisualCaches();
            _shellView?.TrimForBackground(deep: true);
            _fileIndex.Trim(keepRoot: null);
            _purgeSkia(true);
            DeepTrimCount++;
            StartupTrace.Log("memory-trim:deep:ui-end", $"detached={detached}");
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("memory-trim:deep:error", ex);
            return;
        }

        if (runCompactionSynchronously)
        {
            RunCompactionIfStillHidden(generation);
        }
        else
        {
            _ = Task.Run(() => RunCompactionIfStillHidden(generation));
        }
    }

    private void RunLightCompactionIfStillHidden(int expectedGeneration)
    {
        if (_disposed || Volatile.Read(ref _visibilityGeneration) != expectedGeneration)
        {
            return;
        }
        try
        {
            StartupTrace.Log("memory-trim:light-gc:begin");
            var sw = Stopwatch.StartNew();
            _collectAndTrimNativeLight();
            StartupTrace.Log("memory-trim:light-gc:end", $"ms={sw.ElapsedMilliseconds}");
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("memory-trim:light-gc:error", ex);
        }
    }

    private void RunCompactionIfStillHidden(int expectedGeneration)
    {
        if (_disposed || Volatile.Read(ref _visibilityGeneration) != expectedGeneration)
        {
            return;
        }
        try
        {
            StartupTrace.Log("memory-trim:gc:begin");
            var sw = Stopwatch.StartNew();
            _collectAndTrimNative();
            StartupTrace.Log("memory-trim:gc:end", $"ms={sw.ElapsedMilliseconds}");
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("memory-trim:gc:error", ex);
        }
    }

    private void DefaultPurgeSkia(bool includeFontCache)
    {
        try
        {
            SKGraphics.PurgeResourceCache();
            if (includeFontCache)
            {
                SKGraphics.PurgeFontCache();
            }
        }
        catch (Exception)
        {
            // Non-critical hint; ignore on environments without Skia initialized.
        }
        _shellView?.RequestSkiaGpuPurge(aggressive: includeFontCache);
    }

    private void DefaultCollectAndTrimNativeLight()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        // On Windows, TrimProcessMemory() invokes SetProcessWorkingSetSizeEx(-1, -1), which evicts the entire
        // working set of a still-visible window; reserve that for deep hidden trim while keeping macOS/Linux
        // allocator pressure relief (malloc_zone_pressure_relief / malloc_trim) active on light/inactive trim.
        if (!OperatingSystem.IsWindows())
        {
            _memoryTrimmer.TrimProcessMemory();
        }
    }

    private void DefaultCollectAndTrimNative()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        _memoryTrimmer.TrimProcessMemory();
    }

    private void DefaultCollectBackground()
    {
        // Keep foreground post-detach collection strictly non-blocking: never run stop-the-world LOH-compacting
        // Gen2 GCs or OS working-set eviction while the window is visible and active.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);
    }
}
