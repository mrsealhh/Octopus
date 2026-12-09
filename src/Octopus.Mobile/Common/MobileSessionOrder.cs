using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Common;

/// <summary>
/// Pure ordering helper for mobile session lists: pinned sessions stay first, top-level groups are ordered by
/// max effective timestamp descending (<see cref="MobileSessionSortOrder.NewestFirst"/>) or ascending
/// (<see cref="MobileSessionSortOrder.OldestFirst"/>) with <see cref="RemoteSession.HostOrderIndex"/> fallback
/// for legacy hosts, while preserving parent-child nesting intact.
/// </summary>
public static class MobileSessionOrder
{
    public sealed record OrderedSessionGroup(RemoteSession Root, IReadOnlyList<RemoteSession> Children);

    /// <summary>Latest known timestamp for a session (<c>max(LastActivityAt, LastCompletedAt, CreatedAt)</c>), or null when legacy host omitted all timestamps.</summary>
    public static DateTimeOffset? EffectiveTimestamp(RemoteSession session) =>
        Max(Max(session.LastActivityAt, session.LastCompletedAt), session.CreatedAt);

    /// <summary>
    /// Groups sessions into top-level roots with their transitive nested children and orders both top-level groups
    /// and each parent's children according to <paramref name="sortOrder"/>.
    /// </summary>
    public static List<OrderedSessionGroup> BuildOrderedGroups(
        IReadOnlyList<RemoteSession> sessions,
        MobileSessionSortOrder sortOrder)
    {
        if (sessions.Count == 0) return [];

        var byId = new Dictionary<string, RemoteSession>(sessions.Count, StringComparer.Ordinal);
        var originalIndex = new Dictionary<string, int>(sessions.Count, StringComparer.Ordinal);
        for (var i = 0; i < sessions.Count; i++)
        {
            var s = sessions[i];
            if (byId.TryAdd(s.Id, s))
            {
                originalIndex[s.Id] = i;
            }
        }

        var roots = new List<RemoteSession>();
        var childrenByRoot = new Dictionary<string, List<RemoteSession>>(StringComparer.Ordinal);

        for (var i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            var root = ResolveRoot(session, byId, originalIndex);
            if (ReferenceEquals(root, session))
            {
                roots.Add(session);
                childrenByRoot.TryAdd(session.Id, []);
            }
            else
            {
                if (!childrenByRoot.TryGetValue(root.Id, out var list))
                {
                    list = [];
                    childrenByRoot[root.Id] = list;
                }
                list.Add(session);
            }
        }

        var entries = new List<(RemoteSession Root, List<RemoteSession> Children, DateTimeOffset? MaxTimestamp, int HostIndex, int OrigIndex)>(roots.Count);
        foreach (var root in roots)
        {
            var children = childrenByRoot.TryGetValue(root.Id, out var list) ? list : [];
            if (children.Count > 1)
            {
                children.Sort((a, b) => CompareSession(
                    EffectiveTimestamp(a), a.HostOrderIndex, originalIndex.GetValueOrDefault(a.Id),
                    EffectiveTimestamp(b), b.HostOrderIndex, originalIndex.GetValueOrDefault(b.Id),
                    sortOrder));
            }

            var maxTs = EffectiveTimestamp(root);
            foreach (var child in children)
            {
                maxTs = Max(maxTs, EffectiveTimestamp(child));
            }

            entries.Add((root, children, maxTs, root.HostOrderIndex, originalIndex.GetValueOrDefault(root.Id)));
        }

        entries.Sort((a, b) =>
        {
            // Pinned top-level sessions always stay at the top, in host pin order.
            if (a.Root.IsPinned != b.Root.IsPinned)
            {
                return a.Root.IsPinned ? -1 : 1;
            }
            if (a.Root.IsPinned && b.Root.IsPinned)
            {
                var pinHostCmp = a.HostIndex.CompareTo(b.HostIndex);
                return pinHostCmp != 0 ? pinHostCmp : a.OrigIndex.CompareTo(b.OrigIndex);
            }
            return CompareSession(a.MaxTimestamp, a.HostIndex, a.OrigIndex, b.MaxTimestamp, b.HostIndex, b.OrigIndex, sortOrder);
        });

        var result = new List<OrderedSessionGroup>(entries.Count);
        foreach (var entry in entries)
        {
            result.Add(new OrderedSessionGroup(entry.Root, entry.Children));
        }
        return result;
    }

    /// <summary>Returns a flat list with each ordered top-level root immediately followed by its nested children.</summary>
    public static List<RemoteSession> OrderSessions(
        IReadOnlyList<RemoteSession> sessions,
        MobileSessionSortOrder sortOrder)
    {
        var groups = BuildOrderedGroups(sessions, sortOrder);
        var result = new List<RemoteSession>(sessions.Count);
        foreach (var group in groups)
        {
            result.Add(group.Root);
            foreach (var child in group.Children)
            {
                result.Add(child);
            }
        }
        return result;
    }

    private static int CompareSession(
        DateTimeOffset? tsA,
        int hostIndexA,
        int origIndexA,
        DateTimeOffset? tsB,
        int hostIndexB,
        int origIndexB,
        MobileSessionSortOrder sortOrder)
    {
        var hasA = tsA.HasValue;
        var hasB = tsB.HasValue;
        if (hasA != hasB)
        {
            return hasA ? -1 : 1;
        }
        if (hasA && hasB)
        {
            var cmp = sortOrder == MobileSessionSortOrder.NewestFirst
                ? tsB!.Value.CompareTo(tsA!.Value)
                : tsA!.Value.CompareTo(tsB!.Value);
            if (cmp != 0) return cmp;
            var tieHost = hostIndexA.CompareTo(hostIndexB);
            return tieHost != 0 ? tieHost : origIndexA.CompareTo(origIndexB);
        }

        // Legacy hosts without timestamps: fall back to HostOrderIndex (ascending for NewestFirst, reversed for OldestFirst).
        var hostCmp = sortOrder == MobileSessionSortOrder.NewestFirst
            ? hostIndexA.CompareTo(hostIndexB)
            : hostIndexB.CompareTo(hostIndexA);
        if (hostCmp != 0) return hostCmp;
        return sortOrder == MobileSessionSortOrder.NewestFirst
            ? origIndexA.CompareTo(origIndexB)
            : origIndexB.CompareTo(origIndexA);
    }

    private static RemoteSession ResolveRoot(
        RemoteSession session,
        Dictionary<string, RemoteSession> byId,
        Dictionary<string, int> originalIndex)
    {
        var current = session;
        var path = new List<RemoteSession> { current };
        var visitedIndex = new Dictionary<string, int>(StringComparer.Ordinal) { [current.Id] = 0 };
        while (!string.IsNullOrEmpty(current.ParentItemId)
            && byId.TryGetValue(current.ParentItemId, out var parent))
        {
            if (visitedIndex.TryGetValue(parent.Id, out var cycleStart))
            {
                var elected = path[cycleStart];
                var bestIndex = originalIndex.GetValueOrDefault(elected.Id, int.MaxValue);
                for (var k = cycleStart + 1; k < path.Count; k++)
                {
                    var candidate = path[k];
                    var candidateIndex = originalIndex.GetValueOrDefault(candidate.Id, int.MaxValue);
                    if (candidateIndex < bestIndex)
                    {
                        bestIndex = candidateIndex;
                        elected = candidate;
                    }
                }
                return elected;
            }
            visitedIndex[parent.Id] = path.Count;
            path.Add(parent);
            current = parent;
        }
        return current;
    }

    private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a.Value >= b.Value ? a : b;
}
