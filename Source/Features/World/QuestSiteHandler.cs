using System;
using System.Collections.Generic;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Features.World
{
    // A client that shows quest sites sends its owner's whole list; the reply is the list everyone sees. Only such clients get
    // it: an older one keeps its quest sites to itself and draws nobody else's.
    internal static class QuestSiteHandler
    {
        public static void Register()
        {
            KmhRouter.RegisterHandler(KmhProtocol.Kind.QuestSiteRequest, (client, env) => SendSnapshotTo(client));
            KmhRouter.RegisterHandler(KmhProtocol.Kind.QuestSiteSync,    OnSync);
        }

        private static void OnSync(ServerClient client, KmhEnvelope env)
        {
            string user = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(user) || env == null) return;
            if (TooSoon(user, DateTime.UtcNow.Ticks)) return;
            int[] tiles = env.GetIntArray("tiles") ?? Array.Empty<int>();
            int[] layers = env.GetIntArray("layers");
            QuestSiteStore.SyncResult r = QuestSiteStore.Replace(user, tiles, layers, SurfaceTaken(), DateTime.UtcNow);
            if (r.Changed || r.Touched) _savePacer.Request();
            if (r.Refused.Count > 0)
                ServerLog.Verbose($"Quest sites: {user} shows {r.Kept}; not shown: {string.Join("; ", r.Refused.GetRange(0, Math.Min(5, r.Refused.Count)))}");
            if (r.Changed) BroadcastSnapshot(); else SendSnapshotTo(client);
        }

        // A real client sends at most every 2 s and resends an unanswered list, so a faster stream is dropped unanswered.
        internal const int MinSyncGapMs = 1500;
        private static readonly Dictionary<string, long> _lastSync = new Dictionary<string, long>(StringComparer.Ordinal);
        private static readonly KmhPacer _savePacer = new KmhPacer(2000, () => QuestSiteStore.SaveToDisk(), "Quest sites save");

        internal static bool TooSoon(string user, long nowTicks)
        {
            long gap = TimeSpan.FromMilliseconds(MinSyncGapMs).Ticks;
            lock (_lastSync)
            {
                if (_lastSync.TryGetValue(user, out long last) && nowTicks >= last && nowTicks - last < gap) return true;
                if (_lastSync.Count >= 4096)
                    foreach (string k in new List<string>(_lastSync.Keys)) if (nowTicks - _lastSync[k] > gap) _lastSync.Remove(k);
                _lastSync[user] = nowTicks;
                return false;
            }
        }

        private static Func<int, bool> SurfaceTaken()
        {
            var sites = new HashSet<int>(Sites.SiteStore.AllOccupiedTiles());
            return t => sites.Contains(t) || SettlementAt(t);
        }

        // At start, after every store: RWT's own site records (v1.4.0 and older clients made them) become their owners'
        // quest sites, once each. Nothing in RWT's folder is changed.
        internal static QuestSiteStore.AdoptResult AdoptRwtRecords()
        {
#if !RWT_RT
            return null;
#else
            string folder = SubProtocol.Patches.KmhRwtGhosts.Folder;
            if (string.IsNullOrEmpty(folder))
            {
                ServerLog.Warn("Quest sites: RimWorld Together's world-object folder was not found, so its quest-site records from before rel-308 were not adopted; "
                             + "each owner's game sends its own list at join.");
                return null;
            }
            var records = new List<(string Owner, int Layer, int Tile)>();
            foreach (SubProtocol.Patches.KmhRwtGhosts.Record g in SubProtocol.Patches.KmhRwtGhosts.Sites(folder)) records.Add((g.Owner, g.Layer, g.Tile));
            QuestSiteStore.AdoptResult r = QuestSiteStore.AdoptRwtRecords(records, SurfaceTaken(), DateTime.UtcNow);
            if (r.Stopped)
            {
                // Saved at once, so a crash before the next change cannot bring adoption back with the file missing.
                QuestSiteStore.SaveToDisk();
                ServerLog.Info("Quest sites: RimWorld Together records from before rel-308 are not adopted - QuestSites.json was once unreadable and lost the list of those already adopted.");
                return r;
            }
            if (r.Changed) QuestSiteStore.SaveToDisk();
            if (r.Adopted + r.Held + r.Taken + r.Capped > 0)
                ServerLog.Info($"Quest sites: {r.Adopted} RimWorld Together quest-site record(s) from before rel-308 are now their owners' quest sites; "
                             + $"not adopted: {r.Held} on a tile another player's quest site holds, {r.Taken} under a settlement or site, {r.Capped} over a limit. RWT's records are unchanged.");
            return r;
#endif
        }

        // RWT keeps one file per settlement tile and no layer; read the way the settlement re-add guard reads it.
        private static bool SettlementAt(int tile)
        {
#if RWT_RT
            try { return SubProtocol.Patches.Patch_PM_Settlements_OwnReAdd.OwnerOf(tile) != null; }
            catch (Exception) { return false; }
#else
            return false;
#endif
        }

        internal static bool Wants(ServerClient client)
            => client?.IsVerified == true && KmhHandshakeHandler.ClientDeclares(client, KmhCapabilities.QuestSites);

        internal static void SendSnapshotTo(ServerClient client)
        {
            if (Wants(client)) KmhRouter.SendTo(client, KmhProtocol.Kind.QuestSiteSnapshot, QuestSiteStore.Snapshot());
        }

        internal static int BroadcastsForTest;

        internal static void BroadcastSnapshot()
        {
            if (KmhBroadcastBatch.Defer(KmhProtocol.Kind.QuestSiteSnapshot, BroadcastSnapshotNow)) return;
            _pacer.Request();
        }

        private static readonly KmhPacer _pacer = new KmhPacer(1000, BroadcastSnapshotNow, "Quest sites");

        private static void BroadcastSnapshotNow()
        {
            System.Threading.Interlocked.Increment(ref BroadcastsForTest);
            foreach (ServerClient c in Network.ServerClients.Keys) SendSnapshotTo(c);
        }
    }

    // RWT's resetserver drops the world; quest-site records named its tiles and would hold the next world's for a month.
    [HarmonyLib.HarmonyPatch]
    internal static class Patch_CMD_ResetServer_QuestSites
    {
        // By name: the command class sits in a different namespace and assembly across RWT generations.
        internal static System.Reflection.MethodBase Target()
        {
            foreach (System.Reflection.Assembly a in new[] { typeof(Master).Assembly, typeof(CMD_Base).Assembly })
                foreach (Type t in HarmonyLib.AccessTools.GetTypesFromAssembly(a))
                    if (t.Name == "CMD_ResetServer" && typeof(CMD_Base).IsAssignableFrom(t)) return HarmonyLib.AccessTools.DeclaredMethod(t, "Action");
            return null;
        }

        private static bool Prepare() => Target() != null;
        private static System.Reflection.MethodBase TargetMethod() => Target();

        [HarmonyLib.HarmonyPrefix]
        private static void Prefix(out bool __state) => __state = WorldExists();

        // Only when a world stood before and is gone after: a refused or cancelled reset leaves the records alone.
        [HarmonyLib.HarmonyPostfix]
        internal static void Postfix(bool __state)
        {
            try
            {
                if (!__state || WorldExists()) return;
                int n = QuestSiteStore.ClearAll();
                if (n == 0) return;
                QuestSiteStore.SaveToDisk();
                QuestSiteHandler.BroadcastSnapshot();
                ServerLog.Info($"Quest sites: RimWorld Together reset the server, so {n} quest site(s) of the old world were dropped.");
            }
            catch (Exception ex) { ServerLog.Warn($"Quest sites: clearing the old world's quest sites after resetserver failed: {ex.Message}"); }
        }

        internal static Func<bool> WorldForTest;

        // Reflected: the member is a property in some RWT generations and a field in others.
        private static bool WorldExists()
        {
            if (WorldForTest != null) return WorldForTest();
            try
            {
                System.Reflection.PropertyInfo p = typeof(Master).GetProperty("WorldValues", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (p != null) return p.GetValue(null) != null;
                System.Reflection.FieldInfo f = typeof(Master).GetField("WorldValues", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                return f == null || f.GetValue(null) != null;
            }
            catch { return true; }
        }
    }
}
