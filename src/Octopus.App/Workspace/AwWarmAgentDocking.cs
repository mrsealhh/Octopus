using AwAUI.UI;

namespace Octopus.App.Workspace;

/// <summary>
/// Preserves live agent tab view <see cref="Node"/> instances across tab switches and group swaps so returning to a
/// warm agent tab reuses the exact same view instance without rebuilding its visual state.
/// Evicts the least-recently-used hidden entry once <see cref="MaxWarmHiddenViews"/> is exceeded.
/// 1:1 AwAUI counterpart of <c>WarmAgentLogicalOwner</c> / <c>WarmAgentVisualHost</c>.
/// </summary>
public sealed class AwWarmAgentDocking
{
    public const int DefaultMaxWarmHiddenViews = 2;

    private readonly Dictionary<string, Node> _warmViews = new(StringComparer.Ordinal);
    private readonly List<string> _hiddenLru = [];

    public AwWarmAgentDocking(int maxWarmHiddenViews = DefaultMaxWarmHiddenViews)
    {
        MaxWarmHiddenViews = Math.Max(0, maxWarmHiddenViews);
    }

    public int MaxWarmHiddenViews { get; }

    public int WarmCount => _warmViews.Count;

    public int HiddenCount => _hiddenLru.Count;

    public event EventHandler<string>? ViewEvicted;

    public void Register(string itemId, Node view)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        ArgumentNullException.ThrowIfNull(view);
        _warmViews[itemId] = view;
        _hiddenLru.Remove(itemId);
    }

    public bool TryGetWarm(string itemId, out Node? view)
    {
        if (_warmViews.TryGetValue(itemId, out var existing))
        {
            _hiddenLru.Remove(itemId);
            view = existing;
            return true;
        }

        view = null;
        return false;
    }

    public bool Contains(string itemId) => _warmViews.ContainsKey(itemId);

    /// <summary>
    /// Marks <paramref name="itemId"/> as hidden behind another tab while keeping its <see cref="Node"/> instance warm.
    /// Returns any evicted item ids if the hidden warm cache exceeds <see cref="MaxWarmHiddenViews"/>.
    /// </summary>
    public IReadOnlyList<string> MarkHidden(string itemId)
    {
        if (!_warmViews.ContainsKey(itemId))
        {
            return [];
        }

        _hiddenLru.Remove(itemId);
        _hiddenLru.Add(itemId);
        return EvictOverflow();
    }

    public void MarkVisible(string itemId) => _hiddenLru.Remove(itemId);

    public Node? Release(string itemId)
    {
        _hiddenLru.Remove(itemId);
        return _warmViews.Remove(itemId, out var removed) ? removed : null;
    }

    public IReadOnlyList<string> EvictAllHidden()
    {
        if (_hiddenLru.Count == 0)
        {
            return [];
        }

        var evicted = _hiddenLru.ToArray();
        _hiddenLru.Clear();
        foreach (var id in evicted)
        {
            _warmViews.Remove(id);
            ViewEvicted?.Invoke(this, id);
        }

        return evicted;
    }

    public void Clear()
    {
        _hiddenLru.Clear();
        _warmViews.Clear();
    }

    private IReadOnlyList<string> EvictOverflow()
    {
        if (_hiddenLru.Count <= MaxWarmHiddenViews)
        {
            return [];
        }

        var evicted = new List<string>();
        while (_hiddenLru.Count > MaxWarmHiddenViews)
        {
            var oldest = _hiddenLru[0];
            _hiddenLru.RemoveAt(0);
            _warmViews.Remove(oldest);
            evicted.Add(oldest);
            ViewEvicted?.Invoke(this, oldest);
        }

        return evicted;
    }
}
