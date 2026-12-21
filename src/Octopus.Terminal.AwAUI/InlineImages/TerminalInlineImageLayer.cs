using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Threading;
using AwAUI.UI;

namespace Octopus.Terminal.AwAUI.InlineImages;

/// <summary>
/// <see cref="ITerminalRenderLayer"/> that draws Kitty Graphics and iTerm2 (OSC 1337) inline images
/// either below or above terminal text, lazily decoding <see cref="Bitmap"/> instances via <see cref="ImageDecoder"/>
/// with thread-pool offload and LRU disposal.
/// </summary>
public sealed class TerminalInlineImageLayer : ITerminalRenderLayer, IDisposable
{
    private const int MaxCachedBitmaps = 48;

    private readonly Func<TerminalInlineImageStore?> _storeProvider;
    private readonly Func<bool> _enabledProvider;
    private readonly Action? _requestInvalidate;
    private readonly Func<IDispatcher?>? _dispatcherProvider;
    private readonly Dictionary<uint, CachedBitmap> _bitmaps = [];
    private readonly HashSet<uint> _decodingIds = [];
    private readonly HashSet<uint> _activeIds = [];
    private readonly List<uint> _pruneScratch = [];
    private TerminalInlineImageStore? _cachedStore;
    private long _cachedVersion = -1;
    private IReadOnlyList<(TerminalInlineImagePlacement Placement, TerminalInlineImageData Image)> _cachedItems = [];
    private long _accessClock;
    private long _clearGeneration;
    private bool _disposed;

    private sealed class CachedBitmap(TerminalInlineImageData source, Bitmap bitmap)
    {
        public TerminalInlineImageData Source { get; } = source;
        public Bitmap Bitmap { get; } = bitmap;
        public long LastUsed { get; set; }
    }

    public TerminalInlineImageLayer(
        TerminalLayerPlacement placement,
        Func<TerminalInlineImageStore?> storeProvider,
        Func<bool> enabledProvider,
        Action? requestInvalidate = null,
        Func<IDispatcher?>? dispatcherProvider = null)
    {
        Placement = placement;
        _storeProvider = storeProvider;
        _enabledProvider = enabledProvider;
        _requestInvalidate = requestInvalidate;
        _dispatcherProvider = dispatcherProvider;
    }

    public TerminalLayerPlacement Placement { get; }

    public void Render(DrawingContext drawingContext, TerminalRenderContext context)
    {
        if (_disposed || !_enabledProvider()) return;
        var store = _storeProvider();
        if (store is null) return;

        var frame = context.Frame;
        if (frame is null || frame.Rows.Length == 0) return;

        var version = store.Version;
        if (!ReferenceEquals(store, _cachedStore) || version != _cachedVersion)
        {
            _cachedStore = store;
            _cachedVersion = version;
            _cachedItems = store.SnapshotForLayer(belowText: Placement == TerminalLayerPlacement.BelowText);
        }
        var items = _cachedItems;
        if (items.Count == 0)
        {
            if (_bitmaps.Count > 0) ClearBitmaps();
            return;
        }

        var cell0 = context.CellBounds(0, 0, 1);
        var cellW = (double)cell0.Width;
        var cellH = (double)cell0.Height;
        if (cellW <= 0 || cellH <= 0) return;

        var originX = (double)cell0.X;
        var originY = (double)cell0.Y;
        var viewportRows = frame.Rows.Length;
        var viewportCols = frame.Rows[0].Cells.Length;
        var viewportRect = new Rect((float)originX, (float)originY, (float)(viewportCols * cellW), (float)(viewportRows * cellH));
        var topRow = frame.Scrollbar.Offset;
        _activeIds.Clear();

        drawingContext.Save();
        drawingContext.ClipRect(viewportRect);
        try
        {
            foreach (var (placement, img) in items)
            {
                if (img.PixelWidth > 0 && img.PixelHeight > 0)
                {
                    var (estW, estH) = ResolveDisplaySize(
                        placement,
                        new PixelSize(img.PixelWidth, img.PixelHeight),
                        cellW,
                        cellH,
                        viewportRect.Width,
                        viewportRect.Height);
                    if (estW <= 0 || estH <= 0) continue;
                    var estY = originY + ((placement.AnchorRow - topRow) * cellH);
                    var estX = originX + (placement.AnchorCol * cellW);
                    if (estY + estH <= viewportRect.Top || estY >= viewportRect.Bottom
                        || estX + estW <= viewportRect.Left || estX >= viewportRect.Right)
                    {
                        continue;
                    }
                }

                var bitmap = GetOrCreateBitmap(store, img);
                if (bitmap is null)
                {
                    _activeIds.Add(img.ImageId);
                    continue;
                }

                var (drawW, drawH) = ResolveDisplaySize(placement, bitmap.Size, cellW, cellH, viewportRect.Width, viewportRect.Height);
                if (drawW <= 0 || drawH <= 0) continue;

                var viewRow = placement.AnchorRow - topRow;
                var y = originY + (viewRow * cellH);
                var x = originX + (placement.AnchorCol * cellW);
                var dest = new Rect((float)x, (float)y, (float)drawW, (float)drawH);

                if (dest.Bottom <= viewportRect.Top || dest.Top >= viewportRect.Bottom
                    || dest.Right <= viewportRect.Left || dest.Left >= viewportRect.Right)
                {
                    continue;
                }

                _activeIds.Add(img.ImageId);
                drawingContext.DrawImage(bitmap, dest);
            }
        }
        finally
        {
            drawingContext.Restore();
        }

        PruneUnusedBitmaps(_activeIds);
    }

    internal static (double Width, double Height) ResolveDisplaySize(
        TerminalInlineImagePlacement p,
        PixelSize pixelSize,
        double cellW,
        double cellH,
        double viewportW,
        double viewportH)
    {
        if (pixelSize.Width <= 0 || pixelSize.Height <= 0) return (0, 0);

        var targetW = p.Cols > 0 ? p.Cols * cellW : ResolveDimension(p.WidthSpec, cellW, viewportW);
        var targetH = p.Rows > 0 ? p.Rows * cellH : ResolveDimension(p.HeightSpec, cellH, viewportH);

        var aspect = (double)pixelSize.Width / pixelSize.Height;

        if (targetW > 0 && targetH > 0)
        {
            if (p.PreserveAspectRatio)
            {
                var scale = Math.Min(targetW / pixelSize.Width, targetH / pixelSize.Height);
                return (pixelSize.Width * scale, pixelSize.Height * scale);
            }
            return (targetW, targetH);
        }
        if (targetW > 0)
        {
            return (targetW, targetW / aspect);
        }
        if (targetH > 0)
        {
            return (targetH * aspect, targetH);
        }

        var maxW = Math.Max(cellW * 4, viewportW);
        var maxH = Math.Max(cellH * 4, viewportH * 0.6);
        var natW = (double)pixelSize.Width;
        var natH = (double)pixelSize.Height;
        var fit = Math.Min(1.0, Math.Min(maxW / natW, maxH / natH));
        return (natW * fit, natH * fit);
    }

    private static double ResolveDimension(TerminalImageDimension spec, double cellUnit, double viewportUnit) => spec.Unit switch
    {
        TerminalImageDimensionUnit.Cells => spec.Value * cellUnit,
        TerminalImageDimensionUnit.Pixels => spec.Value,
        TerminalImageDimensionUnit.Percent => viewportUnit * (spec.Value / 100.0),
        _ => 0,
    };

    private Bitmap? GetOrCreateBitmap(TerminalInlineImageStore store, TerminalInlineImageData img)
    {
        if (_bitmaps.TryGetValue(img.ImageId, out var cached))
        {
            if (ReferenceEquals(cached.Source, img))
            {
                cached.LastUsed = ++_accessClock;
                return cached.Bitmap;
            }
            cached.Bitmap.Dispose();
            _bitmaps.Remove(img.ImageId);
        }

        var dispatcher = _dispatcherProvider?.Invoke() ?? Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
        if (_requestInvalidate is not null && dispatcher is not null && img.Format == TerminalInlineImageFormat.Encoded)
        {
            if (_decodingIds.Add(img.ImageId))
            {
                var imageId = img.ImageId;
                var generation = Volatile.Read(ref _clearGeneration);
                _ = Task.Run(() => DecodeEncodedImageAsync(store, img, imageId, generation, dispatcher));
            }
            return null;
        }

        return DecodeSynchronously(store, img);
    }

    private void DecodeEncodedImageAsync(
        TerminalInlineImageStore store,
        TerminalInlineImageData img,
        uint imageId,
        long generation,
        IDispatcher dispatcher)
    {
        Bitmap? decoded = null;
        try
        {
            decoded = ImageDecoder.Decode(img.Bytes);
        }
        catch
        {
            decoded?.Dispose();
            decoded = null;
        }

        dispatcher.Post(() =>
        {
            var isCurrentGeneration = Volatile.Read(ref _clearGeneration) == generation;
            if (isCurrentGeneration)
            {
                _decodingIds.Remove(imageId);
            }
            if (_disposed || decoded is null || !isCurrentGeneration)
            {
                decoded?.Dispose();
                return;
            }
            if (!store.ReportDecodedImageSize(img, decoded.Width, decoded.Height))
            {
                decoded.Dispose();
                return;
            }
            StoreBitmap(img, decoded);
            _requestInvalidate?.Invoke();
        });
    }

    private Bitmap? DecodeSynchronously(TerminalInlineImageStore store, TerminalInlineImageData img)
    {
        Bitmap? decoded = null;
        try
        {
            if (img.Format == TerminalInlineImageFormat.Encoded)
            {
                decoded = ImageDecoder.Decode(img.Bytes);
            }
            else if (img.Format == TerminalInlineImageFormat.Rgba32 && img.PixelWidth > 0 && img.PixelHeight > 0)
            {
                decoded = Bitmap.FromRgbaUnpremultiplied(img.Bytes, new PixelSize(img.PixelWidth, img.PixelHeight));
            }
        }
        catch
        {
            decoded?.Dispose();
            return null;
        }

        if (decoded is null) return null;

        if (img.Format == TerminalInlineImageFormat.Encoded
            && !store.ReportDecodedImageSize(img, decoded.Width, decoded.Height))
        {
            decoded.Dispose();
            return null;
        }
        StoreBitmap(img, decoded);
        return decoded;
    }

    private void StoreBitmap(TerminalInlineImageData img, Bitmap decoded)
    {
        if (_bitmaps.TryGetValue(img.ImageId, out var existing))
        {
            existing.Bitmap.Dispose();
        }
        _bitmaps[img.ImageId] = new CachedBitmap(img, decoded) { LastUsed = ++_accessClock };

        while (_bitmaps.Count > MaxCachedBitmaps)
        {
            uint oldestId = 0;
            var oldest = long.MaxValue;
            foreach (var (id, entry) in _bitmaps)
            {
                if (entry.LastUsed < oldest)
                {
                    oldest = entry.LastUsed;
                    oldestId = id;
                }
            }
            if (oldestId == 0 || !_bitmaps.Remove(oldestId, out var evicted)) break;
            evicted.Bitmap.Dispose();
        }
    }

    private void PruneUnusedBitmaps(HashSet<uint> activeIds)
    {
        if (_bitmaps.Count == 0) return;
        _pruneScratch.Clear();
        foreach (var id in _bitmaps.Keys)
        {
            if (!activeIds.Contains(id))
            {
                _pruneScratch.Add(id);
            }
        }
        foreach (var id in _pruneScratch)
        {
            if (_bitmaps.Remove(id, out var stale))
            {
                stale.Bitmap.Dispose();
            }
        }
        _pruneScratch.Clear();
    }

    public void ClearBitmaps()
    {
        Interlocked.Increment(ref _clearGeneration);
        foreach (var entry in _bitmaps.Values)
        {
            entry.Bitmap.Dispose();
        }
        _bitmaps.Clear();
        _decodingIds.Clear();
        _cachedStore = null;
        _cachedVersion = -1;
        _cachedItems = [];
    }

    public void Dispose()
    {
        _disposed = true;
        Interlocked.Increment(ref _clearGeneration);
        ClearBitmaps();
    }
}
