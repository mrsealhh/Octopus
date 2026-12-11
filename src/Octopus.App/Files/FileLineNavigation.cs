using System.Collections.Concurrent;
using CommunityToolkit.Mvvm.Messaging;

namespace Octopus.App.Files;

/// <summary>Broadcast when an existing open file tab should scroll and place the caret at a specific line/column (and optional match length).</summary>
public sealed record FileLineNavigationMessage(string ItemId, int Line, int? Column = null, int? Length = null);

/// <summary>
/// Coordinates pending and live line-number navigation for file tabs so opening a file at a specific line works
/// both for newly created tabs (before async load/layout finishes) and for already-open tabs.
/// </summary>
internal static class FileLineNavigation
{
    private static readonly ConcurrentDictionary<string, (int Line, int? Column, int? Length)> Pending = new(StringComparer.Ordinal);

    public static void Request(string itemId, int line, int? column = null, int? length = null)
    {
        if (string.IsNullOrEmpty(itemId) || line < 1) return;
        var target = (line, column is >= 1 ? column : null, length is >= 1 ? length : null);
        Pending[itemId] = target;
        WeakReferenceMessenger.Default.Send(new FileLineNavigationMessage(itemId, target.line, target.Item2, target.Item3));
    }

    public static bool TryConsumePending(string itemId, out (int Line, int? Column, int? Length) target) =>
        Pending.TryRemove(itemId, out target);

    public static void ClearPending(string itemId) =>
        Pending.TryRemove(itemId, out _);
}
