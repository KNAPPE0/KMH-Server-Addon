using System;
using System.Collections.Generic;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Features.ItemLabels
{
    // defName is the security key; a label is UI-only and may vary by mod or language.
    internal static class ItemLabelCache
    {
        private static readonly object _lock = new object();
        private static Dictionary<string, string> _labels
            = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // First-seen wins and is never overwritten, so one modified client cannot poison the value Site pricing trusts.
        private static Dictionary<string, long> _values
            = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        // Exact price in thousandths for items a whole number misstates: raw food under one silver, chunks worth nothing.
        private static Dictionary<string, long> _milli = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _valueDivergenceWarned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Never changed by a client push, which is what makes a poisoned first-seen value fixable.
        private static HashSet<string> _ownerPinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // First figure a client vouched for under an owner pin, so an unpin reverts to it, not the owner's.
        private static Dictionary<string, long> _clientValues = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        // Used only to consolidate legacy payloads that predate the per-payload mergeable flag.
        private static HashSet<string> _fungible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // A real modpack is a few tens of thousands of defs with short names; anything past that is not a catalog.
        internal const int MaxEntries = 60_000;
        internal const int MaxKeyLength = Util.KmhSafe.MaxDefLength;
        // Past any real item, and low enough that a value times a stack cannot overflow.
        internal const long MaxClientValue = 1_000_000_000;

        internal static bool Acceptable(string key, string value) => Util.KmhSafe.CatalogEntryFits(key, value);


        // Whole catalogs this server took and verified, as "kind:fingerprint": the hello names them so a client with the
        // same one need not send it again. First-seen means a second identical push could add nothing.
        private static List<string> _absorbed = new List<string>();
        internal const int MaxAbsorbed = 24;
        internal const string KindLabels = "labels", KindValues = "values", KindConditions = "conditions", KindPrices = "prices";

        internal static void MarkAbsorbed(string kind, string fingerprint)
        {
            if (string.IsNullOrEmpty(kind) || string.IsNullOrEmpty(fingerprint)) return;
            string key = kind + ":" + fingerprint;
            lock (_lock)
            {
                if (_absorbed.Contains(key)) return;
                _absorbed.Add(key);
                if (_absorbed.Count > MaxAbsorbed) _absorbed.RemoveAt(0);
            }
            SaveToDisk();
        }

        // Only kinds this server still holds, so a deleted catalog file is asked for again.
        internal static List<string> Absorbed()
        {
            bool weather = WeatherDefCache.Count > 0;
            lock (_lock) return Held(_absorbed, _labels.Count > 0, _values.Count > 0, weather, _milli.Count > 0);
        }

        internal static List<string> Held(IEnumerable<string> absorbed, bool labels, bool values, bool conditions, bool prices = false)
        {
            var held = new List<string>();
            foreach (string a in absorbed ?? new string[0])
            {
                bool has = a.StartsWith(KindLabels + ":", StringComparison.Ordinal) ? labels
                         : a.StartsWith(KindValues + ":", StringComparison.Ordinal) ? values
                         : a.StartsWith(KindPrices + ":", StringComparison.Ordinal) ? prices
                         : a.StartsWith(KindConditions + ":", StringComparison.Ordinal) && conditions;
                if (has) held.Add(a);
            }
            return held;
        }

        // Same on the patch side, pinned by one vector in both self-tests. Each field is length-prefixed, so no content
        // can be shifted across an entry boundary to borrow an honest catalog's fingerprint.
        internal static string FingerprintOf(IEnumerable<KeyValuePair<string, string>> entries, IEnumerable<string> flagged)
        {
            var rows = new List<KeyValuePair<string, string>>(entries ?? new KeyValuePair<string, string>[0]);
            rows.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            var marks = new List<string>(flagged ?? new string[0]);
            marks.Sort(string.CompareOrdinal);
            var sb = new System.Text.StringBuilder();
            void Field(string s) { s = s ?? ""; sb.Append(s.Length).Append(':').Append(s); }
            foreach (KeyValuePair<string, string> r in rows) { Field(r.Key); Field(r.Value); }
            sb.Append('#');
            foreach (string m in marks) Field(m);
            byte[] h = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
            return rows.Count + "-" + Convert.ToHexStringLower(h, 0, 16);
        }

        private static readonly HashSet<string> _fullWarned = new HashSet<string>(StringComparer.Ordinal);

        // First-seen also means a flood of junk names can fill the catalog, after which a real def is never valued.
        private static void WarnFullLocked(string kind)
        {
            if (!_fullWarned.Add(kind)) return;
            ServerLog.Warn($"ItemLabels: the item {kind} catalog is full ({MaxEntries} defs), so defs first seen from now on get none. "
                         + "No real modpack is that large - a modified client may have flooded it. To rebuild it, stop the server, "
                         + "delete KMH-Data/Catalog/ItemLabels.json and start again (item values you pinned are in it too).");
        }

        // First-seen wins, like values: site rules and Discord listings read these, so a later push cannot rename
        // a def. Saved only when something was new, or a re-push on every reconnect would rewrite the file.
        public static void Apply(Dictionary<string, string> incoming)
        {
            if (incoming == null || incoming.Count == 0) return;
            int added = 0;
            lock (_lock)
            {
                foreach (KeyValuePair<string, string> kv in incoming)
                {
                    if (!Acceptable(kv.Key, kv.Value)) continue;
                    if (_labels.ContainsKey(kv.Key)) continue;
                    if (_labels.Count >= MaxEntries) { WarnFullLocked("labels"); break; }
                    _labels[kv.Key] = kv.Value;
                    added++;
                }
            }
            if (added > 0)
            {
                SaveToDisk();
                ServerLog.Verbose($"ItemLabels: cache updated ({added} new/changed, {_labels.Count} total)");
            }
        }

        public static void ApplyValues(Dictionary<string, long> incoming)
        {
            if (incoming == null || incoming.Count == 0) return;
            int added = 0, flagged = 0;
            lock (_lock)
            {
                foreach (KeyValuePair<string, long> kv in incoming)
                {
                    if (!Acceptable(kv.Key, "v") || kv.Value <= 0 || kv.Value > MaxClientValue) continue;
                    if (_ownerPinned.Contains(kv.Key))
                    {
                        if (!_clientValues.ContainsKey(kv.Key) && _clientValues.Count < MaxEntries) { _clientValues[kv.Key] = kv.Value; added++; }
                        continue;
                    }
                    if (!_values.TryGetValue(kv.Key, out long existing))
                    {
                        if (_values.Count >= MaxEntries) { WarnFullLocked("values"); continue; }
                        _values[kv.Key] = kv.Value;
                        added++;
                    }
                    else if (existing != kv.Value)
                    {
                        // The baseline is kept, and a large divergence is flagged once so an owner can spot a modified client.
                        double ratio = existing > 0 ? (double)kv.Value / existing : 0;
                        if ((ratio > 1.5 || ratio < 0.5) && _valueDivergenceWarned.Add(kv.Key))
                        {
                            flagged++;
                            ServerLog.Warn($"ItemLabels: {kv.Key} value {kv.Value} diverges from trusted {existing} - kept trusted (possible modified client).");
                        }
                    }
                }
            }
            if (added > 0)
            {
                SaveToDisk();
                ServerLog.Verbose($"ItemLabels: value cache +{added} first-seen ({_values.Count} total)" + (flagged > 0 ? $", {flagged} divergent ignored" : ""));
            }
        }

        // First-seen like values, and never able to contradict one: it may only say what rounding hid.
        public static void ApplyPrices(Dictionary<string, long> incoming)
        {
            if (incoming == null || incoming.Count == 0) return;
            int added = 0;
            lock (_lock)
                foreach (KeyValuePair<string, long> kv in incoming)
                {
                    if (!Acceptable(kv.Key, "p") || kv.Value < 0 || kv.Value > MaxClientValue || _milli.ContainsKey(kv.Key)) continue;
                    if (_milli.Count >= MaxEntries) { WarnFullLocked("prices"); break; }
                    if (!SameWhenRounded(kv.Value, _values.TryGetValue(kv.Key, out long whole) ? whole : 0)) continue;
                    _milli[kv.Key] = kv.Value;
                    added++;
                }
            if (added > 0) SaveToDisk();
        }

        private static bool SameWhenRounded(long milli, long whole) => Math.Abs(milli - whole * 1000) <= 500;

        // -1 when nothing is known about the item. An owner's pin is their word and wins.
        public static long MilliValue(string defName)
        {
            if (string.IsNullOrEmpty(defName)) return -1;
            defName = Util.ItemKey.DefOf(defName);
            lock (_lock)
            {
                bool known = _values.TryGetValue(defName, out long whole) && whole > 0;
                if (!(known && _ownerPinned.Contains(defName)) && _milli.TryGetValue(defName, out long milli)
                    && SameWhenRounded(milli, known ? whole : 0)) return milli;
                return known ? whole * 1000 : -1;
            }
        }

        // A value of 0 or less unpins and reverts the def to whatever clients vouched for it. False: not saved, and undone,
        // since a refund priced from a pin that vanishes at the next start pays a figure the owner never kept.
        public static bool OwnerSetValue(string defName, long value)
        {
            if (string.IsNullOrEmpty(defName)) return false;
            bool hadValue, wasPinned, hadClient;
            long oldValue, oldClient;
            lock (_lock)
            {
                hadValue = _values.TryGetValue(defName, out oldValue);
                wasPinned = _ownerPinned.Contains(defName);
                hadClient = _clientValues.TryGetValue(defName, out oldClient);
                if (value > 0)
                {
                    // An unpinned value is the client's figure; a re-pin must not record the owner's own as one.
                    if (!_ownerPinned.Contains(defName) && _values.TryGetValue(defName, out long vouched)) _clientValues[defName] = vouched;
                    _values[defName] = value; _ownerPinned.Add(defName);
                }
                else if (_ownerPinned.Remove(defName))
                {
                    // No client figure means the next catalog push seeds one, never the owner's number read as vouched.
                    if (_clientValues.TryGetValue(defName, out long vouched)) _values[defName] = vouched;
                    else _values.Remove(defName);
                    _clientValues.Remove(defName);
                }
            }
            if (SaveToDisk()) return true;
            lock (_lock)
            {
                if (hadValue) _values[defName] = oldValue; else _values.Remove(defName);
                if (wasPinned) _ownerPinned.Add(defName); else _ownerPinned.Remove(defName);
                if (hadClient) _clientValues[defName] = oldClient; else _clientValues.Remove(defName);
            }
            return false;
        }

        // Test seam: drops a value a self-test vouched for, so a fake item never outlives its check.
        internal static void ForgetValueForTest(string defName)
        {
            lock (_lock) { _values.Remove(defName ?? ""); _clientValues.Remove(defName ?? ""); _ownerPinned.Remove(defName ?? ""); _milli.Remove(defName ?? ""); }
            SaveToDisk();
        }

        public static (long value, bool pinned) ValueInfo(string defName)
        {
            if (string.IsNullOrEmpty(defName)) return (0, false);
            lock (_lock)
                return (_values.TryGetValue(defName, out long v) ? v : 0, _ownerPinned.Contains(defName));
        }

        // True only when something was newly added, so the caller runs its treasury compaction once rather than every push.
        public static bool MarkFungible(IEnumerable<string> defNames)
        {
            if (defNames == null) return false;
            int added = 0;
            lock (_lock)
                foreach (string d in defNames)
                    if (Acceptable(d, "f") && _fungible.Count < MaxEntries && _fungible.Add(d)) added++;
            if (added > 0) SaveToDisk();
            return added > 0;
        }

        public static long BaseValue(string defName)
        {
            if (string.IsNullOrEmpty(defName)) return 0;
            defName = Util.ItemKey.DefOf(defName);
            lock (_lock)
                return _values.TryGetValue(defName, out long v) ? v : 0;
        }

        // Falls back to the defName, matching the patch side, so a player always sees something readable.
        public static string LabelFor(string defName)
        {
            if (string.IsNullOrEmpty(defName)) return "?";
            if (defName.IndexOf(Util.ItemKey.Sep) >= 0)
            {
                Util.ItemKey.Split(defName, out string d, out string st, out int q);
                return LabelFor(d, st, q);
            }
            lock (_lock)
            {
                return _labels.TryGetValue(defName, out string label) ? label : defName;
            }
        }

        public static string LabelFor(string defName, string stuffDefName, int qualityIndex)
        {
            string baseLabel = LabelFor(defName);
            if (!string.IsNullOrEmpty(stuffDefName))
                baseLabel = $"{LabelFor(stuffDefName)} {baseLabel}";
            string q = Util.ItemKey.QualityName(qualityIndex);
            return q.Length > 0 ? $"{q} {baseLabel}" : baseLabel;
        }

        // Returns null plus candidates when ambiguous, so a Discord command never guesses which item was meant.
        public static string ResolveDefNameByQuery(string query, out List<string> candidates)
        {
            candidates = null;
            if (string.IsNullOrWhiteSpace(query)) return null;
            string q = query.Trim();

            // One pass into priority buckets, because this runs over thousands of labels.
            List<string> exactLabel = null;
            string       exactDef   = null;
            List<string> labelHits  = null;
            List<string> defHits    = null;

            const int CandidateCap = 10;

            lock (_lock)
            {
                foreach (KeyValuePair<string, string> kv in _labels)
                {
                    string defName = kv.Key;
                    string label   = kv.Value;

                    if (string.Equals(label, q, StringComparison.OrdinalIgnoreCase))
                    {
                        if (exactLabel == null) exactLabel = new List<string>();
                        exactLabel.Add(defName);
                        continue;
                    }

                    if (exactDef == null
                        && string.Equals(defName, q, StringComparison.OrdinalIgnoreCase))
                    {
                        exactDef = defName;
                    }

                    // Capped, or a one-letter query would allocate a bucket the size of the whole catalog.
                    if (labelHits == null || labelHits.Count < CandidateCap)
                    {
                        if (label.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            if (labelHits == null) labelHits = new List<string>();
                            labelHits.Add(defName);
                            continue;
                        }
                    }
                    if (defHits == null || defHits.Count < CandidateCap)
                    {
                        if (defName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            if (defHits == null) defHits = new List<string>();
                            defHits.Add(defName);
                        }
                    }
                }
            }

            if (exactLabel != null)
            {
                if (exactLabel.Count == 1) return exactLabel[0];
                candidates = exactLabel;
                return null;
            }
            if (exactDef != null) return exactDef;
            if (labelHits != null)
            {
                if (labelHits.Count == 1) return labelHits[0];
                candidates = labelHits;
                return null;
            }
            if (defHits != null)
            {
                if (defHits.Count == 1) return defHits[0];
                candidates = defHits;
                return null;
            }
            return null;
        }

        public static int Count
        {
            get { lock (_lock) { return _labels.Count; } }
        }

        public static List<(string DefName, string Label, long Value)> AllForCatalog()
        {
            List<(string, string, long)> result = new List<(string, string, long)>();
            lock (_lock)
            {
                foreach (KeyValuePair<string, string> kv in _labels)
                {
                    _values.TryGetValue(kv.Key, out long v);
                    result.Add((kv.Key, kv.Value, v));
                }
            }
            return result;
        }

        public static (string defName, string label, long value)? RandomDeliverable(long minValue, long maxValue, Random rng)
        {
            List<(string, string, long)> pool = new List<(string, string, long)>();
            lock (_lock)
            {
                foreach (KeyValuePair<string, long> kv in _values)
                {
                    if (kv.Value < minValue || kv.Value > maxValue) continue;
                    string d = kv.Key;
                    if (d.StartsWith("Unfinished", StringComparison.OrdinalIgnoreCase)
                        || d.StartsWith("Minified", StringComparison.OrdinalIgnoreCase)
                        || d.StartsWith("Corpse_",  StringComparison.OrdinalIgnoreCase)) continue;
                    if (!_labels.TryGetValue(d, out string label) || string.IsNullOrEmpty(label)) continue;
                    pool.Add((d, label, kv.Value));
                }
            }
            // Any client can add a def nobody else has; a quest for one could only be filled by its inventor.
            if (Sites.SiteCatalogStore.HasCatalog) pool.RemoveAll(e => Sites.SiteCatalogStore.Lookup(e.Item1) == null);
            if (pool.Count == 0) return null;
            return pool[rng.Next(pool.Count)];
        }

        // Copies out, so a Discord command cannot hold or mutate the live dictionary.
        public static List<KeyValuePair<string, string>> Sample(string query, int max)
        {
            List<KeyValuePair<string, string>> result = new List<KeyValuePair<string, string>>();
            bool filtered = !string.IsNullOrWhiteSpace(query);
            string q      = filtered ? query.Trim() : null;
            lock (_lock)
            {
                List<KeyValuePair<string, string>> all = new List<KeyValuePair<string, string>>(_labels);
                all.Sort((a, b) => string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));
                foreach (KeyValuePair<string, string> kv in all)
                {
                    if (filtered)
                    {
                        bool matchKey = kv.Key  .IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
                        bool matchVal = kv.Value.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!matchKey && !matchVal) continue;
                    }
                    result.Add(kv);
                    if (result.Count >= max) break;
                }
            }
            return result;
        }

        public static void LoadFromDisk()
        {
            if (JsonFileStore.TryLoad(KmhDataPaths.ItemLabelsFile, out PersistedState state) && state?.Labels != null)
            {
                lock (_lock)
                {
                    _labels = new Dictionary<string, string>(state.Labels, StringComparer.OrdinalIgnoreCase);
                    if (state.Values != null)
                        _values = new Dictionary<string, long>(state.Values, StringComparer.OrdinalIgnoreCase);
                    if (state.Fungible != null)
                        _fungible = new HashSet<string>(state.Fungible, StringComparer.OrdinalIgnoreCase);
                    if (state.Pinned != null)
                        _ownerPinned = new HashSet<string>(state.Pinned, StringComparer.OrdinalIgnoreCase);
                    if (state.ClientValues != null)
                        _clientValues = new Dictionary<string, long>(state.ClientValues, StringComparer.OrdinalIgnoreCase);
                    if (state.Milli != null)
                        _milli = new Dictionary<string, long>(state.Milli, StringComparer.OrdinalIgnoreCase);
                    _absorbed = state.Absorbed != null ? new List<string>(state.Absorbed) : new List<string>();
                }
                ServerLog.Diag($"ItemLabels: loaded {state.Labels.Count} label(s), {state.Values?.Count ?? 0} value(s) from disk");
            }
        }

        public static bool SaveToDisk()
        {
            // A client push or 'kmh catalog' after a start that died before this loaded would write the owner's pins away.
            if (Maintenance.KmhDataFlush.StoresLoading) return false;
            PersistedState state = new PersistedState();
            long seq;
            lock (_lock)
            {
                state.Labels = new Dictionary<string, string>(_labels, StringComparer.OrdinalIgnoreCase);
                state.Values = new Dictionary<string, long>(_values, StringComparer.OrdinalIgnoreCase);
                state.Fungible = new List<string>(_fungible);
                state.Pinned = new List<string>(_ownerPinned);
                state.ClientValues = new Dictionary<string, long>(_clientValues, StringComparer.OrdinalIgnoreCase);
                state.Milli = new Dictionary<string, long>(_milli, StringComparer.OrdinalIgnoreCase);
                state.Absorbed = new List<string>(_absorbed);
                seq = JsonFileStore.NextSequence();
            }
            return JsonFileStore.Save(KmhDataPaths.ItemLabelsFile, state, seq);
        }

        private class PersistedState
        {
            public Dictionary<string, string> Labels   { get; set; } = new Dictionary<string, string>();
            public Dictionary<string, long>   Values   { get; set; } = new Dictionary<string, long>();
            public List<string>               Fungible { get; set; } = new List<string>();
            public List<string>               Pinned   { get; set; } = new List<string>();
            public Dictionary<string, long>   ClientValues { get; set; } = new Dictionary<string, long>();
            public Dictionary<string, long>   Milli    { get; set; } = new Dictionary<string, long>();
            public List<string>               Absorbed { get; set; } = new List<string>();
        }
    }
}
