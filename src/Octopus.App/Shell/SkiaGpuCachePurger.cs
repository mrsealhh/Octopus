using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Octopus.App.Services;

namespace Octopus.App.Shell;

/// <summary>
/// One-pixel invalidation-only host that reaches the live Skia GPU context from inside Avalonia's render pass.
/// A custom operation is emitted only after <see cref="RequestPurge"/>; ordinary frames contain no operation.
/// </summary>
public sealed class SkiaGpuCachePurger : Control
{
    private const int NoPurge = 0;
    private const int LightPurge = 1;
    private const int AggressivePurge = 2;

    private int _pendingPurge;
    private int _requestGeneration;

    public SkiaGpuCachePurger()
    {
        Width = 1;
        Height = 1;
        IsHitTestVisible = false;
        Focusable = false;
    }

    internal int GpuPurgeOperationCountForTests { get; private set; }

    public void RequestPurge(bool aggressive)
    {
        var generation = Volatile.Read(ref _requestGeneration);
        if (Dispatcher.UIThread.CheckAccess())
        {
            QueuePurge(aggressive, generation);
        }
        else
        {
            Dispatcher.UIThread.Post(() => QueuePurge(aggressive, generation));
        }
    }

    /// <summary>
    /// Cancels any pending purge request (including one queued while the window was hidden/minimized)
    /// so restoring or activating the window never purges the GPU cache on the first visible frame.
    /// </summary>
    public void CancelPendingPurge()
    {
        Interlocked.Increment(ref _requestGeneration);
        Interlocked.Exchange(ref _pendingPurge, NoPurge);
    }

    internal bool IsGenerationCurrent(int expectedGeneration) =>
        Volatile.Read(ref _requestGeneration) == expectedGeneration;

    private void QueuePurge(bool aggressive, int expectedGeneration)
    {
        if (Volatile.Read(ref _requestGeneration) != expectedGeneration)
        {
            return;
        }
        var requested = aggressive ? AggressivePurge : LightPurge;
        while (true)
        {
            var current = Volatile.Read(ref _pendingPurge);
            if (current >= requested || Interlocked.CompareExchange(ref _pendingPurge, requested, current) == current)
            {
                break;
            }
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var generation = Volatile.Read(ref _requestGeneration);
        var purge = Interlocked.Exchange(ref _pendingPurge, NoPurge);
        if (purge == NoPurge) return;
        GpuPurgeOperationCountForTests++;
        context.Custom(new GpuPurgeDrawOperation(
            new Rect(0, 0, 1, 1),
            aggressive: purge == AggressivePurge,
            owner: this,
            expectedGeneration: generation));
    }

    internal static GpuPurgeDrawOperation CreateOperationForTests(bool aggressive, Action<bool> onExecute) =>
        new(new Rect(0, 0, 1, 1), aggressive, owner: null, expectedGeneration: 0, onExecuteForTests: onExecute);

    internal sealed class GpuPurgeDrawOperation(
        Rect bounds,
        bool aggressive,
        SkiaGpuCachePurger? owner,
        int expectedGeneration,
        Action<bool>? onExecuteForTests = null) : ICustomDrawOperation
    {
        private int _executed;

        public Rect Bounds => bounds;
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => false;
        public void Dispose() { }

        internal void ExecuteForTests()
        {
            if (Interlocked.Exchange(ref _executed, 1) != 0) return;
            if (owner is not null && !owner.IsGenerationCurrent(expectedGeneration)) return;
            onExecuteForTests?.Invoke(aggressive);
        }

        public void Render(ImmediateDrawingContext context)
        {
            // Avalonia's compositor retains the draw list until the visual is invalidated again;
            // execute each purge operation at most once across any retained replays without triggering
            // a redundant follow-up InvalidateVisual() pass that would immediately refill the GPU cache.
            if (Interlocked.Exchange(ref _executed, 1) != 0) return;
            if (owner is not null && !owner.IsGenerationCurrent(expectedGeneration)) return;
            try
            {
                if (onExecuteForTests is not null)
                {
                    onExecuteForTests(aggressive);
                    return;
                }
                var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
                if (leaseFeature is null) return;
                using var lease = leaseFeature.Lease();
                if (lease.GrContext is not { IsAbandoned: false } gr) return;

                gr.GetResourceCacheUsage(out var beforeCount, out var beforeBytes);
                gr.Flush();
                if (aggressive)
                {
                    gr.PurgeResources();
                }
                else
                {
                    gr.PurgeUnlockedResources(scratchResourcesOnly: false);
                }
                gr.GetResourceCacheUsage(out var afterCount, out var afterBytes);
                StartupTrace.Log("skia:purge-gpu-cache", $"aggressive={aggressive} before={beforeCount}/{beforeBytes} after={afterCount}/{afterBytes}");
            }
            catch (Exception ex)
            {
                StartupTrace.LogException("skia:purge-gpu-cache:error", ex);
            }
        }
    }
}
