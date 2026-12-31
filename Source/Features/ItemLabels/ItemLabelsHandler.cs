using KMHServerAddon.Diagnostics;
using KMHServerAddon.Features.ItemLabels.Dto;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Features.ItemLabels
{
    // Fire-and-forget: a client pushes its catalog at handshake and never waits for an answer.
    internal static class ItemLabelsHandler
    {
        // The client sends 800 entries per envelope and pushes once per join; this is a few joins' worth.
        internal const int MaxEntriesPerPush = 1_000;
        internal const int MaxPushesPerWindow = 200, PushWindowSeconds = 600;
        private static readonly Util.KmhRateWindow _pushes = new Util.KmhRateWindow();
        private static readonly object _pushLock = new object();

        internal static int CompactionsRequested;
        internal static void PushForTest(ServerClient client, KmhEnvelope env) => OnPush(client, env);

        internal static bool Admit(ServerClient client, int entries)
        {
            string who = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(who) || entries > MaxEntriesPerPush) return false;
            lock (_pushLock) return _pushes.Allow(who, System.DateTime.UtcNow.Ticks, MaxPushesPerWindow, PushWindowSeconds);
        }

        public static void Register()
        {
            KmhRouter.RegisterHandler(KmhProtocol.Kind.ItemLabels,    OnPush);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.ItemValues,    OnValues);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.ItemPrices,    OnPrices);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.ConditionDefs, OnConditions);
        }

        // Chunks of one push, kept only to check the fingerprint once the last arrives; capped and aged like site catalogs.
        private sealed class Pending
        {
            public string Fingerprint = "";
            public int Total;
            public readonly HashSet<int> Seen = new HashSet<int>();
            public readonly Dictionary<string, string> Entries = new Dictionary<string, string>(System.StringComparer.Ordinal);
            public readonly HashSet<string> Flagged = new HashSet<string>(System.StringComparer.Ordinal);
            public System.DateTime StartedUtc = System.DateTime.UtcNow;
            public long Chars;
        }
        private static readonly Dictionary<string, Pending> _pending = new Dictionary<string, Pending>(System.StringComparer.OrdinalIgnoreCase);
        private static readonly object _pendingLock = new object();
        internal const int MaxPendingPushes = 64, MaxChunksPerPush = 128;
        // Real catalogs average under 50 characters an entry; entry counts alone let one account park hundreds of MB.
        internal const long MaxPendingChars = ItemLabelCache.MaxEntries * 64L, MaxPendingCharsAll = 4 * MaxPendingChars;
        private static long _pendingCharsAll;
        private static readonly System.TimeSpan PendingTtl = System.TimeSpan.FromMinutes(5);

        internal static long PendingCharsForTest { get { lock (_pendingLock) return _pendingCharsAll; } }
        internal static bool PendingForTest(string user, string kind) { lock (_pendingLock) return _pending.ContainsKey(user + "\n" + kind); }

        private static void ForgetLocked(string key)
        {
            if (_pending.TryGetValue(key, out Pending p)) { _pendingCharsAll -= p.Chars; _pending.Remove(key); }
        }

        internal static void Track(string user, string kind, string fingerprint, int index, int total,
                                   IEnumerable<KeyValuePair<string, string>> entries, IEnumerable<string> flagged)
        {
            if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(fingerprint) || total <= 0 || total > MaxChunksPerPush || index <= 0 || index > total) return;
            int maxEntries = ItemLabelCache.MaxEntries;
            Pending whole;
            lock (_pendingLock)
            {
                System.DateTime now = System.DateTime.UtcNow;
                var stale = new List<string>();
                foreach (KeyValuePair<string, Pending> kv in _pending) if (now - kv.Value.StartedUtc > PendingTtl) stale.Add(kv.Key);
                foreach (string k in stale) ForgetLocked(k);

                string key = user + "\n" + kind;
                if (!_pending.TryGetValue(key, out Pending p) || p.Fingerprint != fingerprint || p.Total != total)
                {
                    if (!_pending.ContainsKey(key) && _pending.Count >= MaxPendingPushes) return;
                    ForgetLocked(key);
                    _pending[key] = p = new Pending { Fingerprint = fingerprint, Total = total };
                }
                if (!p.Seen.Add(index)) return;
                long added = 0;
                if (entries != null)
                    foreach (KeyValuePair<string, string> e in entries)
                        if (e.Key != null) { string v = e.Value ?? ""; p.Entries[e.Key] = v; added += e.Key.Length + v.Length; }
                if (flagged != null) foreach (string f in flagged) if (f != null && p.Flagged.Add(f)) added += f.Length;
                p.Chars += added;
                _pendingCharsAll += added;
                if (p.Entries.Count > maxEntries || p.Chars > MaxPendingChars || _pendingCharsAll > MaxPendingCharsAll) { ForgetLocked(key); return; }
                if (p.Seen.Count < p.Total) return;
                ForgetLocked(key);
                whole = p;
            }
            // Outside the lock: the pending set is no longer reachable by anyone else once removed.
            if (ItemLabelCache.FingerprintOf(whole.Entries, whole.Flagged) == fingerprint) ItemLabelCache.MarkAbsorbed(kind, fingerprint);
            else ServerLog.Verbose($"ItemLabels: {user}'s {kind} push did not match its own fingerprint - applied, not remembered.");
        }


        private static string UserOf(ServerClient client) => client?.GetData<UserFile>()?.Username;

        private static IEnumerable<KeyValuePair<string, string>> AsText(Dictionary<string, long> values)
        {
            if (values == null) yield break;
            foreach (KeyValuePair<string, long> kv in values)
                yield return new KeyValuePair<string, string>(kv.Key, kv.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        private static void OnConditions(ServerClient client, KmhEnvelope env)
        {
            ItemLabelsPush payload = env?.DataAs<ItemLabelsPush>();
            if (payload?.Labels == null || payload.Labels.Count == 0) return;
            if (!Admit(client, payload.Labels.Count)) return;
            WeatherDefCache.Apply(payload.Labels);
            Track(UserOf(client), ItemLabelCache.KindConditions, payload.Fingerprint, payload.ChunkIndex, payload.ChunkTotal, payload.Labels, null);
            ServerLog.Verbose(
                $"WeatherDefs: received {payload.Labels.Count} condition defs from {client?.GetData<UserFile>()?.Username ?? "?"}");
        }

        private static void OnPush(ServerClient client, KmhEnvelope env)
        {
            ItemLabelsPush payload = env?.DataAs<ItemLabelsPush>();
            if (payload?.Labels == null || payload.Labels.Count == 0)
            {
                ServerLog.Verbose($"ItemLabels: push from {client?.GetData<UserFile>()?.Username ?? "?"} had no labels");
                return;
            }
            // The flags name this chunk's own defs, so the cap is the larger list; their sum refused every plain-resource chunk.
            if (!Admit(client, System.Math.Max(payload.Labels.Count, payload.Fungible?.Count ?? 0))) return;
            ItemLabelCache.Apply(payload.Labels);
            bool newFungible = ItemLabelCache.MarkFungible(payload.Fungible);
            Track(UserOf(client), ItemLabelCache.KindLabels, payload.Fingerprint, payload.ChunkIndex, payload.ChunkTotal, payload.Labels, payload.Fungible);
            ServerLog.Verbose(
                $"ItemLabels: received {payload.Labels.Count} entries from {client?.GetData<UserFile>()?.Username ?? "?"}");
            // Only when a def became fungible: the compaction walks every vault under the treasury lock.
            if (newFungible) { CompactionsRequested++; Features.Treasury.TreasuryStore.CompactFungiblePayloads(); }
        }

        private static void OnPrices(ServerClient client, KmhEnvelope env)
        {
            ItemLabelsPush payload = env?.DataAs<ItemLabelsPush>();
            if (payload?.Values == null || payload.Values.Count == 0) return;
            if (!Admit(client, payload.Values.Count)) return;
            ItemLabelCache.ApplyPrices(payload.Values);
            Track(UserOf(client), ItemLabelCache.KindPrices, payload.Fingerprint, payload.ChunkIndex, payload.ChunkTotal, AsText(payload.Values), null);
        }

        private static void OnValues(ServerClient client, KmhEnvelope env)
        {
            ItemLabelsPush payload = env?.DataAs<ItemLabelsPush>();
            if (payload?.Values == null || payload.Values.Count == 0) return;
            if (!Admit(client, payload.Values.Count)) return;
            ItemLabelCache.ApplyValues(payload.Values);
            Track(UserOf(client), ItemLabelCache.KindValues, payload.Fingerprint, payload.ChunkIndex, payload.ChunkTotal, AsText(payload.Values), null);
            ServerLog.Verbose(
                $"ItemLabels: received {payload.Values.Count} base values from {client?.GetData<UserFile>()?.Username ?? "?"}");
        }
    }
}
