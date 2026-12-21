using System.Buffers;

namespace Octopus.Remote.Transport;

/// <summary>
/// A byte slice optionally backed by <see cref="ArrayPool{T}.Shared"/>. Disposing returns the backing array once when
/// pooled. A default instance (<see cref="HasValue"/> == false) represents end-of-stream.
/// </summary>
public struct RentedBuffer : IDisposable
{
    private byte[]? _array;
    private readonly int _offset;
    private readonly int _length;
    private readonly bool _pooled;

    private RentedBuffer(byte[]? array, int offset, int length, bool pooled)
    {
        _array = array;
        _offset = offset;
        _length = length;
        _pooled = pooled;
    }

    /// <summary>Sentinel representing end-of-stream (no message).</summary>
    public static RentedBuffer None => default;

    /// <summary>A valid zero-length message requiring no pool return.</summary>
    public static RentedBuffer Empty => new([], 0, 0, pooled: false);

    public readonly bool HasValue => _array is not null;

    public readonly bool IsPooled => _pooled;

    public readonly byte[]? Array => _array;

    public readonly int Offset => _offset;

    public readonly int Length => _length;

    public readonly ReadOnlyMemory<byte> Memory => _array is null ? ReadOnlyMemory<byte>.Empty : _array.AsMemory(_offset, _length);

    public readonly Span<byte> Span => _array is null ? Span<byte>.Empty : _array.AsSpan(_offset, _length);

    /// <summary>Rents a buffer from <see cref="ArrayPool{T}.Shared"/> for <paramref name="length"/> bytes.</summary>
    public static RentedBuffer Rent(int length)
    {
        if (length == 0) return Empty;
        return new RentedBuffer(ArrayPool<byte>.Shared.Rent(length), 0, length, pooled: true);
    }

    /// <summary>Wraps a slice of an array rented from <see cref="ArrayPool{T}.Shared"/> and takes ownership of returning it.</summary>
    public static RentedBuffer FromPooled(byte[] array, int offset, int length) =>
        new(array, offset, length, pooled: true);

    /// <summary>Wraps a non-pooled array (or null for <see cref="None"/>); <see cref="Dispose"/> does not return it to the pool.</summary>
    public static RentedBuffer Wrap(byte[]? array) =>
        array is null ? None : new RentedBuffer(array, 0, array.Length, pooled: false);

    /// <summary>
    /// Transfers ownership of the backing array into a new view with <paramref name="offset"/> and <paramref name="length"/>,
    /// clearing this instance so a subsequent <see cref="Dispose"/> is a no-op.
    /// </summary>
    public RentedBuffer Take(int offset, int length)
    {
        var array = _array;
        _array = null;
        return new RentedBuffer(array, offset, length, _pooled);
    }

    public void Dispose()
    {
        var array = _array;
        _array = null;
        if (_pooled && array is not null)
        {
            ArrayPool<byte>.Shared.Return(array);
        }
    }
}
