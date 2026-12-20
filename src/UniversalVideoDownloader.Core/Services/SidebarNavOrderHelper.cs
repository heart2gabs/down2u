namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Manages persistent ordering and drag-and-drop reordering of the 6 primary sidebar navigation items.
/// </summary>
public static class SidebarNavOrderHelper
{
    public static readonly IReadOnlyList<string> DefaultOrder =
    [
        "home",
        "downloads",
        "history",
        "converter",
        "tools",
        "capture"
    ];

    public static List<string> CreateDefaultOrder() => [.. DefaultOrder];

    public static List<string> NormalizeOrder(IEnumerable<string>? rawOrder)
    {
        var result = new List<string>(DefaultOrder.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (rawOrder is not null)
        {
            foreach (var raw in rawOrder)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                var normalized = raw.Trim().ToLowerInvariant();
                if (DefaultOrder.Contains(normalized, StringComparer.OrdinalIgnoreCase) && seen.Add(normalized))
                    result.Add(normalized);
            }
        }

        foreach (var id in DefaultOrder)
        {
            if (seen.Add(id))
                result.Add(id);
        }

        return result;
    }

    public static List<string> Reorder(
        IEnumerable<string>? currentOrder,
        string sourceId,
        string targetId,
        bool insertAfter)
    {
        var list = NormalizeOrder(currentOrder);
        if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(targetId))
            return list;

        var srcNorm = sourceId.Trim().ToLowerInvariant();
        var tgtNorm = targetId.Trim().ToLowerInvariant();
        if (string.Equals(srcNorm, tgtNorm, StringComparison.OrdinalIgnoreCase))
            return list;

        var srcIdx = list.FindIndex(id => string.Equals(id, srcNorm, StringComparison.OrdinalIgnoreCase));
        var tgtIdx = list.FindIndex(id => string.Equals(id, tgtNorm, StringComparison.OrdinalIgnoreCase));
        if (srcIdx < 0 || tgtIdx < 0)
            return list;

        var moved = list[srcIdx];
        list.RemoveAt(srcIdx);

        var newTgtIdx = list.FindIndex(id => string.Equals(id, tgtNorm, StringComparison.OrdinalIgnoreCase));
        var insertIdx = insertAfter ? newTgtIdx + 1 : newTgtIdx;
        insertIdx = Math.Clamp(insertIdx, 0, list.Count);
        list.Insert(insertIdx, moved);
        return list;
    }
}
