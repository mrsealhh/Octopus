
namespace Octopus.App.Explorer;

/// <summary>
/// Pure ordering and width-budget layout policy for plugin-contributed tabs in the right explorer panel (#393).
/// </summary>
public static class AwPluginPanelOverflowPolicy
{
    public static IReadOnlyList<T> Sort<T>(
        IReadOnlyList<T> items,
        Func<T, string> getId,
        IReadOnlyList<string>? savedOrder)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(getId);

        if (items.Count <= 1 || savedOrder is not { Count: > 0 })
        {
            return items;
        }

        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < savedOrder.Count; i++)
        {
            var id = savedOrder[i];
            if (!string.IsNullOrWhiteSpace(id))
            {
                rank.TryAdd(id, i);
            }
        }

        if (rank.Count == 0)
        {
            return items;
        }

        return items
            .Select((item, originalIndex) => (Item: item, Rank: rank.GetValueOrDefault(getId(item), int.MaxValue), Index: originalIndex))
            .OrderBy(static entry => entry.Rank)
            .ThenBy(static entry => entry.Index)
            .Select(static entry => entry.Item)
            .ToList();
    }

    public static List<string> MoveVisiblePanel(
        IReadOnlyList<string> visibleIds,
        IReadOnlyList<string>? savedOrder,
        string panelId,
        int targetVisibleIndex)
    {
        ArgumentNullException.ThrowIfNull(visibleIds);

        if (visibleIds.Count == 0)
        {
            return savedOrder is null ? [] : [.. savedOrder];
        }

        var reorderedVisible = visibleIds.ToList();
        var currentIdx = reorderedVisible.FindIndex(id => string.Equals(id, panelId, StringComparison.Ordinal));
        if (currentIdx < 0)
        {
            return savedOrder is null ? reorderedVisible : [.. savedOrder];
        }

        var clampedTarget = Math.Clamp(targetVisibleIndex, 0, reorderedVisible.Count - 1);
        if (clampedTarget != currentIdx)
        {
            reorderedVisible.RemoveAt(currentIdx);
            reorderedVisible.Insert(clampedTarget, panelId);
        }

        var seen = new HashSet<string>(reorderedVisible, StringComparer.Ordinal);
        if (savedOrder is not null)
        {
            foreach (var id in savedOrder)
            {
                if (!string.IsNullOrWhiteSpace(id) && seen.Add(id))
                {
                    reorderedVisible.Add(id);
                }
            }
        }

        return reorderedVisible;
    }

    public static int ComputeInlinePluginCount(
        double availableWidth,
        double outerChrome,
        double builtInCollapsedSum,
        double builtInMaxGain,
        IReadOnlyList<double> pluginCollapsedWidths,
        IReadOnlyList<double> pluginExpandedGains,
        double overflowButtonReserve)
    {
        ArgumentNullException.ThrowIfNull(pluginCollapsedWidths);
        ArgumentNullException.ThrowIfNull(pluginExpandedGains);

        var count = pluginCollapsedWidths.Count;
        if (count == 0 || double.IsNaN(availableWidth) || availableWidth <= 0)
        {
            return count;
        }

        var allWidth = outerChrome + builtInCollapsedSum + Sum(pluginCollapsedWidths, count)
            + Math.Max(builtInMaxGain, Max(pluginExpandedGains, count));
        if (allWidth <= availableWidth)
        {
            return count;
        }

        var budgetWithOverflow = Math.Max(0, availableWidth - overflowButtonReserve);
        var inlineCount = 0;
        var runningCollapsed = builtInCollapsedSum;
        var runningMaxGain = builtInMaxGain;
        for (var i = 0; i < count; i++)
        {
            var nextCollapsed = runningCollapsed + pluginCollapsedWidths[i];
            var nextMaxGain = Math.Max(runningMaxGain, pluginExpandedGains[i]);
            if (outerChrome + nextCollapsed + nextMaxGain <= budgetWithOverflow)
            {
                runningCollapsed = nextCollapsed;
                runningMaxGain = nextMaxGain;
                inlineCount = i + 1;
            }
            else
            {
                break;
            }
        }

        return inlineCount;
    }

    private static double Sum(IReadOnlyList<double> values, int count)
    {
        var total = 0.0;
        for (var i = 0; i < count; i++)
        {
            total += values[i];
        }

        return total;
    }

    private static double Max(IReadOnlyList<double> values, int count)
    {
        var max = 0.0;
        for (var i = 0; i < count; i++)
        {
            if (values[i] > max)
            {
                max = values[i];
            }
        }

        return max;
    }
}
