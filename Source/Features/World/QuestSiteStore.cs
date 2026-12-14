using System;
using System.Collections.Generic;
using System.Linq;
using KMHServerAddon.Features.World.Dto;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Features.World
{
    // Every player's quest sites as the world map shows them to the others. Only the owner's own game sends its list, whole,
    // on each change and each join: nobody else can add or end a record, and a lost file fills again as players join.
    internal static class QuestSiteStore
    {
        internal const int SurfaceLayer = 0;
        internal const int MaxLayerId = 63;
        internal const int MaxTileId = 50_000_000;
        internal const int MaxPerOwner = 40;
        internal const int MaxTotal = 5000;
        internal static readonly TimeSpan Unrefreshed = TimeSpan.FromDays(30);
        private static readonly long RefreshSaveTicks = TimeSpan.FromHours(1).Ticks;

        private static readonly object _lock = new object();
        private static readonly Dictionary<string, QuestSiteRecord> _byKey = new Dictionary<string, QuestSiteRecord>(StringComparer.Ordinal);
        private static long _revision;
        private static long _sharedRevision = -1;
        private static QuestSiteSnapshot _shared;

        private static string Key(int layer, int tile) => layer + ":" + tile;

        internal static long Revision { get { lock (_lock) return _revision; } }
        internal static int Count { get { lock (_lock) return _byKey.Count; } }

        internal sealed class SyncResult
        {
            public int Kept;
            public bool Changed;
            // A refresh old enough that a restart would lose it, so the caller saves even with nothing changed.
            public bool Touched;
            public readonly List<string> Refused = new List<string>();
        }

        // surfaceTaken: a settlement, site or outpost already stands on that surface tile. It is read without this
        // store's lock, so it must not call back into it.
        internal static SyncResult Replace(string owner, IList<int> tiles, IList<int> layers, Func<int, bool> surfaceTaken, DateTime nowUtc)
        {
            var r = new SyncResult();
            if (string.IsNullOrEmpty(owner)) return r;
            var wanted = new List<(int Layer, int Tile)>();
            var asked = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < (tiles?.Count ?? 0); i++)
            {
                int tile = tiles[i], layer = layers != null && i < layers.Count ? layers[i] : SurfaceLayer;
                if (tile < 0 || tile > MaxTileId || layer < 0 || layer > MaxLayerId) { r.Refused.Add($"{layer}:{tile} is not a world tile"); continue; }
                if (!asked.Add(Key(layer, tile))) continue;
                if (wanted.Count >= MaxPerOwner) { r.Refused.Add($"{layer}:{tile} is over {MaxPerOwner} quest sites"); continue; }
                wanted.Add((layer, tile));
            }
            var taken = new HashSet<string>(StringComparer.Ordinal);
            if (surfaceTaken != null)
                foreach ((int layer, int tile) in wanted)
                    if (layer == SurfaceLayer && surfaceTaken(tile)) taken.Add(Key(layer, tile));

            lock (_lock)
            {
                // A dropped record must reach the file and the players' maps like any other change.
                if (PruneLocked(nowUtc) > 0) r.Changed = true;
                var keep = new HashSet<string>(StringComparer.Ordinal);
                foreach ((int layer, int tile) in wanted)
                {
                    string k = Key(layer, tile);
                    if (_byKey.TryGetValue(k, out QuestSiteRecord held) && held.Owner != owner)
                    { r.Refused.Add($"{k} holds another player's quest site"); continue; }
                    if (held == null)
                    {
                        // A record already held stays held: whatever came later was placed over a reserved tile.
                        if (taken.Contains(k)) { r.Refused.Add($"{k} holds a settlement, site or outpost"); continue; }
                        if (_byKey.Count >= MaxTotal) { r.Refused.Add($"{k}: the server holds {MaxTotal} quest sites"); continue; }
                        _byKey[k] = held = new QuestSiteRecord { Owner = owner, LayerId = layer, TileId = tile };
                        r.Changed = true;
                    }
                    if (nowUtc.Ticks - held.SeenUtcTicks > RefreshSaveTicks) r.Touched = true;
                    held.SeenUtcTicks = nowUtc.Ticks;
                    keep.Add(k);
                    r.Kept++;
                }
                foreach (string k in _byKey.Where(kv => kv.Value.Owner == owner && !keep.Contains(kv.Key)).Select(kv => kv.Key).ToList())
                {
                    _byKey.Remove(k);
                    r.Changed = true;
                }
                if (r.Changed) _revision++;
            }
            return r;
        }

        private static int PruneLocked(DateTime nowUtc)
        {
            long cutoff = (nowUtc - Unrefreshed).Ticks;
            List<string> stale = _byKey.Where(kv => kv.Value.SeenUtcTicks < cutoff).Select(kv => kv.Key).ToList();
            foreach (string k in stale) _byKey.Remove(k);
            if (stale.Count > 0) _revision++;
            return stale.Count;
        }

        // Records RimWorld Together kept before rel-308 are few and no current client adds one, so the set stays small.
        internal const int MaxAdopted = 20_000;
        private static readonly HashSet<string> _adopted = new HashSet<string>(StringComparer.Ordinal);

        private static string AdoptedKey(string owner, int layer, int tile) => owner + "|" + Key(layer, tile);

        internal sealed class AdoptResult
        {
            public int Adopted, Known, Held, Taken, Capped;
            public bool Changed, Stopped;
        }

        private static bool _adoptionStopped;
        internal static bool AdoptionStopped { get { lock (_lock) return _adoptionStopped; } }

        // Each RimWorld Together quest-site record becomes its owner's record once, on the rules of the owner's own list:
        // a tile already held or built on keeps what holds it. Later the owner's own list alone keeps or ends it.
        internal static AdoptResult AdoptRwtRecords(IEnumerable<(string Owner, int Layer, int Tile)> records, Func<int, bool> surfaceTaken, DateTime nowUtc)
        {
            var r = new AdoptResult();
            var fresh = new List<(string Owner, int Layer, int Tile)>();
            lock (_lock)
            {
                if (_adoptionStopped) { r.Stopped = true; return r; }
                foreach ((string owner, int layer, int tile) in records ?? Enumerable.Empty<(string, int, int)>())
                    if (!string.IsNullOrEmpty(owner) && tile >= 0 && tile <= MaxTileId && layer >= 0 && layer <= MaxLayerId)
                    {
                        if (_adopted.Contains(AdoptedKey(owner, layer, tile))) r.Known++;
                        else fresh.Add((owner, layer, tile));
                    }
            }
            var taken = new HashSet<int>();
            if (surfaceTaken != null)
                foreach ((string _, int layer, int tile) in fresh)
                    if (layer == SurfaceLayer && surfaceTaken(tile)) taken.Add(tile);

            lock (_lock)
            {
                if (PruneLocked(nowUtc) > 0) r.Changed = true;
                foreach ((string owner, int layer, int tile) in fresh)
                {
                    if (_adopted.Count >= MaxAdopted) { r.Capped++; continue; }
                    if (!_adopted.Add(AdoptedKey(owner, layer, tile))) { r.Known++; continue; }
                    r.Changed = true;
                    string k = Key(layer, tile);
                    if (_byKey.TryGetValue(k, out QuestSiteRecord held)) { if (held.Owner == owner) r.Known++; else r.Held++; continue; }
                    if (layer == SurfaceLayer && taken.Contains(tile)) { r.Taken++; continue; }
                    if (_byKey.Count >= MaxTotal || _byKey.Values.Count(v => v.Owner == owner) >= MaxPerOwner) { r.Capped++; continue; }
                    _byKey[k] = new QuestSiteRecord { Owner = owner, LayerId = layer, TileId = tile, SeenUtcTicks = nowUtc.Ticks };
                    r.Adopted++;
                }
                if (r.Adopted > 0) _revision++;
            }
            return r;
        }

        internal static int DropOwner(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return 0;
            lock (_lock)
            {
                List<string> gone = _byKey.Where(kv => kv.Value.Owner == owner).Select(kv => kv.Key).ToList();
                foreach (string k in gone) _byKey.Remove(k);
                if (gone.Count > 0) _revision++;
                return gone.Count;
            }
        }

        // A new world: every record named a tile of the old one. The adoption ledger stays, so RWT leftovers are not taken again.
        internal static int ClearAll()
        {
            lock (_lock)
            {
                int n = _byKey.Count;
                _byKey.Clear();
                if (n > 0) _revision++;
                return n;
            }
        }

        internal static string ReservedBy(int tile, int layer = SurfaceLayer)
        {
            lock (_lock) return _byKey.TryGetValue(Key(layer, tile), out QuestSiteRecord r) ? r.Owner : null;
        }

        internal static List<int> SurfaceTiles()
        {
            lock (_lock) return _byKey.Values.Where(r => r.LayerId == SurfaceLayer).Select(r => r.TileId).ToList();
        }

        internal static List<(string Owner, int Count)> Owners()
        {
            lock (_lock) return _byKey.Values.GroupBy(r => r.Owner).Select(g => (g.Key, g.Count())).OrderBy(o => o.Key, StringComparer.Ordinal).ToList();
        }

        // One list for every player, built once per change; handed out read-only.
        internal static QuestSiteSnapshot Snapshot()
        {
            lock (_lock)
            {
                if (_shared == null || _sharedRevision != _revision)
                {
                    _shared = new QuestSiteSnapshot
                    {
                        Revision = _revision,
                        Sites = _byKey.Values.OrderBy(r => r.LayerId).ThenBy(r => r.TileId)
                                      .Select(r => new QuestSiteEntry { Owner = r.Owner, LayerId = r.LayerId, TileId = r.TileId }).ToList(),
                    };
                    _sharedRevision = _revision;
                }
                return _shared;
            }
        }

        public static void LoadFromDisk()
        {
            bool existed = System.IO.File.Exists(KmhDataPaths.QuestSitesFile);
            if (!JsonFileStore.TryLoad(KmhDataPaths.QuestSitesFile, out QuestSiteState s) || s == null)
            {
                if (!existed) return;
                lock (_lock) _adoptionStopped = true;
                Diagnostics.ServerLog.Warn("Quest sites: QuestSites.json could not be read, so RimWorld Together records from before rel-308 are no longer adopted; "
                                         + "each owner's game sends its own list again at join.");
                return;
            }
            lock (_lock)
            {
                _adoptionStopped = s.RwtAdoptionStopped;
                _byKey.Clear();
                foreach (QuestSiteRecord r in s.Sites ?? new List<QuestSiteRecord>())
                    if (r != null && !string.IsNullOrEmpty(r.Owner) && r.TileId >= 0 && r.TileId <= MaxTileId && r.LayerId >= 0 && r.LayerId <= MaxLayerId)
                        _byKey[Key(r.LayerId, r.TileId)] = r;
                _adopted.Clear();
                foreach (string a in s.RwtAdopted ?? new List<string>())
                    if (!string.IsNullOrEmpty(a) && _adopted.Count < MaxAdopted) _adopted.Add(a);
                PruneLocked(DateTime.UtcNow);
                _revision++;
            }
            Diagnostics.ServerLog.Diag($"Quest sites: loaded {Count} quest site(s) shown on other players' world maps.");
        }

        public static bool SaveToDisk()
        {
            var s = new QuestSiteState();
            long seq;
            lock (_lock)
            {
                foreach (QuestSiteRecord r in _byKey.Values)
                    s.Sites.Add(new QuestSiteRecord { Owner = r.Owner, LayerId = r.LayerId, TileId = r.TileId, SeenUtcTicks = r.SeenUtcTicks });
                s.RwtAdopted.AddRange(_adopted.OrderBy(a => a, StringComparer.Ordinal));
                s.RwtAdoptionStopped = _adoptionStopped;
                seq = JsonFileStore.NextSequence();
            }
            return JsonFileStore.Save(KmhDataPaths.QuestSitesFile, s, seq);
        }

        internal static void ClearForTest(string owner)
        {
            DropOwner(owner);
            lock (_lock) _adopted.RemoveWhere(a => a.StartsWith(owner + "|", StringComparison.Ordinal));
        }
        internal static void StopAdoptionForTest(bool stopped) { lock (_lock) _adoptionStopped = stopped; }
        internal static List<QuestSiteRecord> ExportForTest()
        {
            lock (_lock) return _byKey.Values.Select(r => new QuestSiteRecord { Owner = r.Owner, LayerId = r.LayerId, TileId = r.TileId, SeenUtcTicks = r.SeenUtcTicks }).ToList();
        }
        internal static void ImportForTest(List<QuestSiteRecord> records)
        {
            lock (_lock) { _byKey.Clear(); foreach (QuestSiteRecord r in records) _byKey[Key(r.LayerId, r.TileId)] = r; _revision++; }
        }
        internal static void AgeForTest(string owner, TimeSpan by)
        {
            lock (_lock) foreach (QuestSiteRecord r in _byKey.Values) if (r.Owner == owner) r.SeenUtcTicks -= by.Ticks;
        }
    }
}
