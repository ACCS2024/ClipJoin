using System.Collections.ObjectModel;

namespace ClipJoin.Services;

internal static class ManualOrder
{
    // Traverse from the leading edge so each selected run moves by at most one row.
    public static void MoveOne<T>(ObservableCollection<T> items, IReadOnlySet<T> selected, bool down)
    {
        int step = down ? 1 : -1;
        for (int i = down ? items.Count - 2 : 1; i >= 0 && i < items.Count; i -= step)
        {
            if (selected.Contains(items[i]) && !selected.Contains(items[i + step]))
                items.Move(i, i + step);
        }
    }

    // The insertion point is a gap in the original list. Keep both sets in their original order.
    public static void MoveTo<T>(ObservableCollection<T> items, IReadOnlySet<T> selected, int insertionIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(insertionIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(insertionIndex, items.Count);

        var indices = Enumerable.Range(0, items.Count).Where(i => selected.Contains(items[i])).ToArray();
        int start = insertionIndex - indices.Count(i => i < insertionIndex);

        // Move left-going items first, then right-going ones in reverse order. This
        // keeps the source indices of all pending moves valid, even for sparse selections.
        for (int i = 0; i < indices.Length; i++)
            if (indices[i] > start + i)
                items.Move(indices[i], start + i);

        for (int i = indices.Length - 1; i >= 0; i--)
            if (indices[i] < start + i)
                items.Move(indices[i], start + i);
    }
}
