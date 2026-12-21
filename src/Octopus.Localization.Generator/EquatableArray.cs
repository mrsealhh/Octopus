using System.Collections;
using System.Collections.Immutable;

namespace Octopus.Localization.Generator;

/// <summary>
/// Value-equatable immutable array wrapper for Roslyn incremental generator pipeline caching.
/// </summary>
internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T>
    where T : IEquatable<T>
{
    private readonly T[]? _array;

    public static readonly EquatableArray<T> Empty = new(Array.Empty<T>());

    public EquatableArray(T[]? array)
    {
        _array = array;
    }

    public EquatableArray(ImmutableArray<T> array)
    {
        _array = array.IsDefaultOrEmpty ? Array.Empty<T>() : [.. array];
    }

    public int Length => _array?.Length ?? 0;

    public bool IsEmpty => Length == 0;

    public T this[int index] => (_array ?? Array.Empty<T>())[index];

    public bool Equals(EquatableArray<T> other)
    {
        var left = _array;
        var right = other._array;

        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return (left?.Length ?? 0) == 0 && (right?.Length ?? 0) == 0;
        }

        if (left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (!left[i].Equals(right[i]))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

    public override int GetHashCode()
    {
        var array = _array;
        if (array is null || array.Length == 0)
        {
            return 0;
        }

        unchecked
        {
            var hash = 17;
            for (var i = 0; i < array.Length; i++)
            {
                hash = (hash * 31) + array[i].GetHashCode();
            }

            return hash;
        }
    }

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)(_array ?? Array.Empty<T>())).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public static bool operator ==(EquatableArray<T> left, EquatableArray<T> right) => left.Equals(right);

    public static bool operator !=(EquatableArray<T> left, EquatableArray<T> right) => !left.Equals(right);
}
