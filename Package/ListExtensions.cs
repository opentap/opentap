using System.Collections.Generic;

namespace OpenTap.Package
{
    internal static class ListExtensions
    {
        /// <summary>
        /// Finds the range of elements comparing equal to 'item' in a sorted list.
        /// Returns the inclusive (start, stop) indexes, or (-1, -1) if no element matches.
        /// </summary>
        public static (int start, int stop) BinarySearchRange<T>(this IReadOnlyList<T> list, T item, IComparer<T> comparer)
        {
            // First index where list[i] >= item.
            int lo = 0, hi = list.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (comparer.Compare(list[mid], item) < 0) lo = mid + 1;
                else hi = mid;
            }
            int start = lo;
            if (start == list.Count || comparer.Compare(list[start], item) != 0)
                return (-1, -1);

            // First index where list[i] > item.
            hi = list.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (comparer.Compare(list[mid], item) <= 0) lo = mid + 1;
                else hi = mid;
            }
            return (start, lo - 1);
        }
    }
}
