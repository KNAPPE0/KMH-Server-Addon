using System;
using System.Collections.Generic;

namespace KMHServerAddon.Util
{
    internal static class KmhRetention
    {
        // The oldest prunable rows past `keep`, in list order, each judged once so a row cannot change verdict mid-pick.
        public static List<T> Oldest<T>(IEnumerable<T> rows, Func<T, bool> prunable, int keep)
        {
            var picked = new List<T>();
            if (rows == null) return picked;
            foreach (T r in rows) if (prunable(r)) picked.Add(r);
            int drop = picked.Count - Math.Max(0, keep);
            if (drop <= 0) picked.Clear();
            else picked.RemoveRange(drop, picked.Count - drop);
            return picked;
        }

        // Removed by their own keys; the caller holds the lock that guards the map.
        public static int RemoveWhere<TKey, T>(Dictionary<TKey, T> map, Func<T, bool> match)
        {
            var gone = new List<TKey>();
            foreach (KeyValuePair<TKey, T> kv in map) if (match(kv.Value)) gone.Add(kv.Key);
            foreach (TKey k in gone) map.Remove(k);
            return gone.Count;
        }

        // Exactly the rows picked: re-deciding here could drop one whose state changed after the caller acted on the pick.
        public static int Remove<T>(List<T> rows, List<T> picked) where T : class
        {
            if (rows == null || picked == null || picked.Count == 0) return 0;
            var gone = new HashSet<T>(picked, ReferenceEqualityComparer.Instance);
            return rows.RemoveAll(gone.Contains);
        }
    }
}
