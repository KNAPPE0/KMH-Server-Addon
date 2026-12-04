using System;
using System.Collections.Generic;

namespace KMHServerAddon.Security
{
    internal static class KmhSeenGuardSelfTest
    {
        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();
            long t0 = 0;
            long min = TimeSpan.FromMinutes(1).Ticks;

            var g = new KmhSeenGuard(TimeSpan.FromMinutes(10));
            bool firstNew = g.MarkIfNew("a", t0);
            bool dupSame  = !g.MarkIfNew("a", t0 + min);
            r.Add(("SeenGuard: new then duplicate", firstNew && dupSame, "first new, repeat suppressed"));

            bool newAfterWindow = g.MarkIfNew("a", t0 + TimeSpan.FromMinutes(11).Ticks);
            r.Add(("SeenGuard: expires after window", newAfterWindow, "re-usable after 10 min"));

            var g2 = new KmhSeenGuard(TimeSpan.FromMinutes(10));
            for (int i = 0; i < 200; i++) g2.MarkIfNew("old-" + i, t0);
            long twentyLater = t0 + TimeSpan.FromMinutes(20).Ticks;
            bool recentNew = g2.MarkIfNew("recent", twentyLater);
            bool recentDup = !g2.MarkIfNew("recent", twentyLater + min);
            bool pruned    = g2.Count < 50;
            r.Add(("SeenGuard: prune keeps recent ids", recentNew && recentDup && pruned, $"no replay hole after prune ({g2.Count} kept)"));

            bool emptyOk = g.MarkIfNew("", t0) && g.MarkIfNew("", t0);
            r.Add(("SeenGuard: empty key never suppressed", emptyOk, "no key = always allowed"));

            // A flood of fresh ids used to rescan the whole table on every add once it passed the prune size.
            var g3 = new KmhSeenGuard(TimeSpan.FromMinutes(10));
            for (int i = 0; i < 5000; i++) g3.MarkIfNew("burst-" + i, t0 + i);
            int burstScans = g3.Prunes;
            bool stillDedups = !g3.MarkIfNew("burst-7", t0 + 6000);
            g3.MarkIfNew("later", t0 + TimeSpan.FromMinutes(2).Ticks);
            bool scansAgain = g3.Prunes > burstScans;
            r.Add(("SeenGuard: a burst of fresh ids inside one window scans the table at most once, and pruning resumes later",
                burstScans <= 1 && stillDedups && scansAgain, $"{burstScans} scan(s) for 5000 ids, dedup held {stillDedups}, later scan {scansAgain}"));

            return r;
        }
    }
}
