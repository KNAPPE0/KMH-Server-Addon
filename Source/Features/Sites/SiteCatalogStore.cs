using System;
using System.Collections.Generic;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Features.Sites.Dto;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Features.Sites
{
    // The first catalog sets the fingerprint, and a differing client is ignored rather than allowed to overwrite it.
    internal static class SiteCatalogStore
    {
        private static readonly object _lock = new object();
        private static readonly Dictionary<string, SiteOutputMetadata> _byDef =
            new Dictionary<string, SiteOutputMetadata>(StringComparer.OrdinalIgnoreCase);

        private static string _fingerprint = "";
        // Hash of the pushed classification itself: the fingerprint is the pusher's own label and is broadcast to all.
        private static string _contentHash = "";
        private static string _establishedBy = "";
        private static DateTime _establishedUtc;
        private static int _rejectedPushes;

        public static bool HasCatalog { get { lock (_lock) return _byDef.Count > 0; } }
        public static int  Count      { get { lock (_lock) return _byDef.Count; } }
        public static string Fingerprint   { get { lock (_lock) return _fingerprint; } }
        public static string EstablishedBy { get { lock (_lock) return _establishedBy; } }
        public static int  RejectedPushes  { get { lock (_lock) return _rejectedPushes; } }

        // A partial catalog must not read as complete, or half the modpack classifies as Unknown and disappears.
        private sealed class Pending
        {
            public string Fingerprint = "";
            public int    Total;
            public readonly HashSet<int> SeenChunks = new HashSet<int>();
            public readonly List<SiteOutputMetadata> Meta = new List<SiteOutputMetadata>();
            public long   Chars;
            public DateTime StartedUtc = DateTime.UtcNow;
        }

        private static readonly Dictionary<string, Pending> _pending =
            new Dictionary<string, Pending>(StringComparer.OrdinalIgnoreCase);

        // A client that disconnects mid-stream must not hold a slot forever, and its next connect re-pushes anyway.
        private static readonly TimeSpan PendingTtl = TimeSpan.FromMinutes(5);

        public enum PushResult { Accumulating, Accepted, Rejected, Ignored }

        public static PushResult Accept(string username, string fingerprint, int chunkIndex, int chunkTotal,
                                        List<SiteOutputMetadata> meta, out string detail)
        {
            detail = "";
            if (string.IsNullOrWhiteSpace(username)) { detail = "no sender"; return PushResult.Ignored; }
            if (meta == null || meta.Count == 0)     { detail = "empty chunk"; return PushResult.Ignored; }

            fingerprint = (fingerprint ?? "").Trim();
            if (chunkTotal <= 0) chunkTotal = 1;
            if (chunkIndex <= 0) chunkIndex = 1;
            if (chunkTotal > MaxChunks || chunkIndex > MaxChunks) { detail = $"over {MaxChunks} chunks"; return PushResult.Ignored; }

            lock (_lock)
            {
                PrunePendingLocked();

                if (!_pending.TryGetValue(username, out Pending p) || p.Fingerprint != fingerprint)
                {
                    // A changed fingerprint mid-stream starts over, rather than blending two catalogs into neither.
                    p = new Pending { Fingerprint = fingerprint, Total = chunkTotal };
                    _pending[username] = p;
                }

                if (!p.SeenChunks.Add(chunkIndex)) { detail = $"duplicate chunk {chunkIndex}"; return PushResult.Ignored; }
                if (p.Meta.Count + meta.Count > MaxEntries)
                { _pending.Remove(username); detail = $"over {MaxEntries} entries"; return PushResult.Ignored; }
                p.Chars += CharsOf(meta);
                if (p.Chars > MaxPendingChars)
                { _pending.Remove(username); detail = $"over {MaxPendingChars} characters"; return PushResult.Ignored; }
                if (PendingCharsLocked() > MaxPendingCharsTotal)
                { _pending.Remove(username); detail = "too many catalogs arriving at once - it is sent again on the next join"; return PushResult.Ignored; }
                p.Total = Math.Max(p.Total, chunkTotal);
                p.Meta.AddRange(meta);

                if (p.SeenChunks.Count < p.Total)
                {
                    detail = $"{p.SeenChunks.Count}/{p.Total} chunks";
                    return PushResult.Accumulating;
                }

                _pending.Remove(username);
                return CommitLocked(username, p, out detail);
            }
        }

        private static PushResult CommitLocked(string username, Pending p, out string detail)
        {
            bool first = _byDef.Count == 0 || string.IsNullOrEmpty(_fingerprint);

            if (!first && !string.Equals(_fingerprint, p.Fingerprint, StringComparison.Ordinal))
            {
                _rejectedPushes++;
                detail = $"fingerprint {p.Fingerprint} != established {_fingerprint} (from {_establishedBy})";
                // Warned rather than silenced: an owner being probed by a modified client has to be able to see it.
                ServerLog.Warn($"Site catalog: REFUSED a catalog from '{username}' - {detail}. "
                             + "The established catalog is unchanged. If this is a legitimate modpack change, "
                             + "run 'kmh site-catalog reset' and let a client re-push.");
                return PushResult.Rejected;
            }

            string hash = ContentHash(p.Meta);
            if (!first)
            {
                // Same catalog again (a reconnect): nothing to do, and no settle to pay for.
                if (string.Equals(hash, _contentHash, StringComparison.Ordinal)) { detail = "unchanged"; return PushResult.Ignored; }
                _rejectedPushes++;
                detail = $"content differs from the catalog established by {_establishedBy} under the same fingerprint";
                ServerLog.Warn($"Site catalog: REFUSED a catalog from '{username}' - {detail}. The established catalog is unchanged; "
                             + "run 'kmh site-catalog reset' if the owner changed the modpack.");
                return PushResult.Rejected;
            }

            Classify(p.Meta);

            ReplaceDefsLocked(p.Meta);
            _fingerprint   = p.Fingerprint;
            _contentHash   = hash;
            _establishedBy = username;
            _establishedUtc = DateTime.UtcNow;

            // Every later catalog was refused or ignored above, so only the first one is ever adopted.
            detail = $"{_byDef.Count} def(s), fingerprint {_fingerprint}";
            return PushResult.Accepted;
        }

        private static void ReplaceDefsLocked(List<SiteOutputMetadata> meta)
        {
            _byDef.Clear();
            foreach (SiteOutputMetadata m in meta)
            {
                if (m == null || string.IsNullOrWhiteSpace(m.DefName)) continue;
                _byDef[m.DefName.Trim()] = m;
            }
        }

        internal const int MaxChunks = 64;
        internal const int MaxEntries = 60_000;
        // The entry cap bounds rows, not their strings; 60,000 real defs run to about 20M characters.
        internal const long MaxPendingChars = 32L * 1024 * 1024;
        // All pending pushes together, or a crowd joining at once holds gigabytes.
        internal const long MaxPendingCharsTotal = 128L * 1024 * 1024;

        private static long PendingCharsLocked()
        {
            long n = 0;
            foreach (Pending p in _pending.Values) n += p.Chars;
            return n;
        }

        internal static long PendingCharsForTest() { lock (_lock) return PendingCharsLocked(); }

        private static long CharsOf(List<SiteOutputMetadata> meta)
        {
            long n = 0;
            foreach (SiteOutputMetadata m in meta)
                if (m != null)
                    n += (m.DefName?.Length ?? 0) + (m.Label?.Length ?? 0) + (m.FoodType?.Length ?? 0)
                       + CharsOf(m.Categories) + CharsOf(m.StuffCategories) + CharsOf(m.Tags);
            return n;
        }

        private static long CharsOf(List<string> xs)
        {
            long n = 0;
            if (xs != null) foreach (string x in xs) n += x?.Length ?? 0;
            return n;
        }

        // Only what a client pushes and the classifier reads; the label is display text and varies by language.
        internal static string ContentHash(IEnumerable<SiteOutputMetadata> meta)
        {
            var lines = new List<string>();
            foreach (SiteOutputMetadata m in meta ?? new List<SiteOutputMetadata>())
            {
                if (m == null || string.IsNullOrWhiteSpace(m.DefName)) continue;
                lines.Add(string.Join("|", m.DefName.Trim().ToLowerInvariant(), Sorted(m.Categories), Sorted(m.StuffCategories),
                                      Sorted(m.Tags), m.IsIngestible ? "1" : "0"));
            }
            lines.Sort(StringComparer.Ordinal);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines))));
        }

        private static string Sorted(List<string> xs)
        {
            var copy = new List<string>();
            foreach (string x in xs ?? new List<string>()) if (!string.IsNullOrEmpty(x)) copy.Add(x.Trim().ToLowerInvariant());
            copy.Sort(StringComparer.Ordinal);
            return string.Join(",", copy);
        }

        // An owner override beats the classifier, so a modded item can be corrected without patching KMH.
        internal static void Classify(List<SiteOutputMetadata> meta)
        {
            if (meta == null) return;
            SitesConfig cfg = SitesConfig.Current;
            foreach (SiteOutputMetadata m in meta)
            {
                if (m == null) continue;
                string over = cfg?.FamilyOverrideFor(m.DefName);
                if (!string.IsNullOrEmpty(over) && SiteOutputFamilies.IsKnown(over))
                {
                    m.Family = over;
                    m.Source = "override";
                }
                else
                {
                    string classified = SiteOutputClassifier.Classify(m);
                    m.Family = ResolveFamily(classified, cfg?.Output.UnknownFamily);
                    m.Source = m.Family == classified ? "classifier" : "unknown-default";
                }
                m.Skill = SiteOutputFamilies.SkillFor(m.Family);
            }
        }

        // Empty leaves it unclassified, which every archetype refuses: guessing a family would make this exploitable.
        internal static string ResolveFamily(string classified, string unknownFallback)
        {
            if (classified != SiteOutputFamilies.Unknown) return classified;
            string fallback = (unknownFallback ?? "").Trim().ToLowerInvariant();
            return SiteOutputFamilies.IsKnown(fallback) ? fallback : SiteOutputFamilies.Unknown;
        }

        private static void PrunePendingLocked()
        {
            if (_pending.Count == 0) return;
            DateTime cutoff = DateTime.UtcNow - PendingTtl;
            List<string> stale = null;
            foreach (var kv in _pending)
                if (kv.Value.StartedUtc < cutoff) (stale ?? (stale = new List<string>())).Add(kv.Key);
            if (stale == null) return;
            foreach (string k in stale) _pending.Remove(k);
        }

        public static SiteOutputMetadata Lookup(string defName)
        {
            if (string.IsNullOrWhiteSpace(defName)) return null;
            lock (_lock) return _byDef.TryGetValue(defName.Trim(), out SiteOutputMetadata m) ? m : null;
        }

        // Unknown is a real answer, not a failure, and must never quietly fall back to Crafting.
        public static string FamilyOf(string defName)
            => Lookup(defName)?.Family ?? SiteOutputFamilies.Unknown;

        // Empty for Unknown: a site that cannot say which skill it needs must not pretend it needs Crafting.
        public static string SkillOf(string defName)
        {
            SiteOutputMetadata m = Lookup(defName);
            return m == null ? "" : (m.Skill ?? "");
        }

        internal sealed class PersistedState
        {
            public string Fingerprint { get; set; } = "";
            public string EstablishedBy { get; set; } = "";
            public long   EstablishedUtcTicks { get; set; }
            public List<SiteOutputMetadata> Meta { get; set; } = new List<SiteOutputMetadata>();
        }

        public static void LoadFromDisk()
        {
            if (!JsonFileStore.TryLoad(KmhDataPaths.SiteCatalogFile, out PersistedState state) || state?.Meta == null) return;
            // Re-classified on load, or a stored family would silently outlive the rule that produced it.
            Classify(state.Meta);
            lock (_lock)
            {
                ReplaceDefsLocked(state.Meta);
                _fingerprint    = state.Fingerprint ?? "";
                _contentHash    = _byDef.Count > 0 ? ContentHash(_byDef.Values) : "";
                _establishedBy  = state.EstablishedBy ?? "";
                _establishedUtc = state.EstablishedUtcTicks > 0 ? new DateTime(state.EstablishedUtcTicks, DateTimeKind.Utc) : DateTime.MinValue;
            }
            ServerLog.Diag($"Site catalog: loaded {Count} classified def(s) (fingerprint {Fingerprint}).");
        }

        public static bool SaveToDisk()
        {
            PersistedState state;
            long seq;
            lock (_lock)
            {
                state = new PersistedState
                {
                    Fingerprint = _fingerprint,
                    EstablishedBy = _establishedBy,
                    EstablishedUtcTicks = _establishedUtc == DateTime.MinValue ? 0 : _establishedUtc.Ticks,
                    Meta = KmhDeepCopy.OfList(_byDef.Values),
                };
                seq = JsonFileStore.NextSequence();
            }
            // A refused write stays on JsonFileStore's unsaved list, and the sweeper's flush writes it again.
            return JsonFileStore.Save(KmhDataPaths.SiteCatalogFile, state, seq);
        }

        // Admin-only and explicit: an automatic reset would hand the whole guard to whoever reconnects last.
        public static void Reset()
        {
            lock (_lock)
            {
                _byDef.Clear(); _pending.Clear();
                _fingerprint = ""; _contentHash = ""; _establishedBy = ""; _establishedUtc = DateTime.MinValue;
                _rejectedPushes = 0;
            }
            ServerLog.Warn("Site catalog: reset - the next client push will establish a new catalog.");
        }

        internal static void ResetForTest() => Reset();
    }
}
