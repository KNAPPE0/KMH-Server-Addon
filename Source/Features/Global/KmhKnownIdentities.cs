using System;
using System.Collections.Generic;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Features.Global
{
    internal sealed class KnownIdentity
    {
        public string GlobalId { get; set; } = "";
        public long   SeenUnix { get; set; }
        // A secret only this server gave this account's game, so a login replayed from another server cannot use the binding.
        public string ResumeHash { get; set; } = "";
        public long   ResumeIssuedUnix { get; set; }
        // When this server first saw the account's game running on a verified session; 0 means it never ranks here.
        public long   PlayedUnix { get; set; }
        // The latest verified sign-in, kept in memory: the file is rewritten at most daily, so SeenUnix can lag a day.
        [Newtonsoft.Json.JsonIgnore]
        public long   VerifiedUnix { get; set; }
    }

    internal sealed class KnownIdentityFile
    {
        // 2: PlayedUnix. Accounts already known under 1 are taken as having played, so release day empties no board.
        public int SchemaVersion { get; set; } = 2;
        public Dictionary<string, KnownIdentity> ByUsername { get; set; }
            = new Dictionary<string, KnownIdentity>(StringComparer.OrdinalIgnoreCase);
    }

    // Only verified tickets write this, so a ban still binds the name when the player later joins ticketless.
    internal static class KmhKnownIdentities
    {
        internal const int MaxEntries = 20000;
        private const long RefreshSeconds = 86400;

        private static readonly object _lock = new object();
        private static KnownIdentityFile _file;

        private static KnownIdentityFile File_
        {
            get
            {
                lock (_lock)
                {
                    if (_file != null) return _file;
                    _file = JsonFileStore.TryLoad(KmhDataPaths.KnownIdentitiesFile, out KnownIdentityFile loaded) && loaded != null
                          ? loaded : new KnownIdentityFile();
                    _file.ByUsername = new Dictionary<string, KnownIdentity>(
                        _file.ByUsername ?? new Dictionary<string, KnownIdentity>(), StringComparer.OrdinalIgnoreCase);
                    if (_file.SchemaVersion < 2)
                    {
                        foreach (KnownIdentity k in _file.ByUsername.Values)
                            if (k != null && k.PlayedUnix == 0) k.PlayedUnix = Math.Max(1, k.SeenUnix);
                        _file.SchemaVersion = 2;
                    }
                    return _file;
                }
            }
        }

        // Untrimmed: RWT keeps "Name " apart from "Name", and trimming would let the padded twin rebind the real player.
        public static void Learn(string username, string globalId, long nowUnix)
        {
            username = username ?? "";
            globalId = (globalId ?? "").Trim();
            if (username.Trim().Length == 0 || globalId.Length == 0) return;
            lock (_lock)
            {
                KnownIdentityFile f = File_;
                if (f.ByUsername.TryGetValue(username, out KnownIdentity k) && k.GlobalId == globalId
                    && nowUnix - k.SeenUnix < RefreshSeconds)
                {
                    if (nowUnix > k.VerifiedUnix) k.VerifiedUnix = nowUnix;
                    return;
                }
                var next = new KnownIdentity { GlobalId = globalId, SeenUnix = nowUnix, VerifiedUnix = nowUnix };
                if (k != null && k.GlobalId == globalId)
                { next.ResumeHash = k.ResumeHash; next.ResumeIssuedUnix = k.ResumeIssuedUnix; next.PlayedUnix = k.PlayedUnix; }
                f.ByUsername[username] = next;
                if (f.ByUsername.Count > MaxEntries) EvictOldestLocked(f);
                if (!JsonFileStore.Save(KmhDataPaths.KnownIdentitiesFile, f))
                    ServerLog.Warn("Global: could not write the known-identity list; it is held in memory until the next verified join.");
            }
        }

        public static string IdFor(string username)
        {
            if (string.IsNullOrWhiteSpace(username)) return "";
            lock (_lock) return File_.ByUsername.TryGetValue(username, out KnownIdentity k) ? k.GlobalId ?? "" : "";
        }

        // Written only by a valid ticket; measured from the latest one this process saw, or the file's daily mark after a restart.
        public static bool VerifiedWithin(string username, long nowUnix, long maxAgeSeconds)
        {
            if (string.IsNullOrWhiteSpace(username)) return false;
            lock (_lock)
                return File_.ByUsername.TryGetValue(username, out KnownIdentity k) && !string.IsNullOrEmpty(k?.GlobalId)
                    && nowUnix - Math.Max(k.SeenUnix, k.VerifiedUnix) <= maxAgeSeconds;
        }

        // The first running game seen from this account on a verified session; written once.
        public static void NotePlayed(string username, long nowUnix)
        {
            if (string.IsNullOrWhiteSpace(username)) return;
            lock (_lock)
            {
                KnownIdentityFile f = File_;
                if (!f.ByUsername.TryGetValue(username, out KnownIdentity k) || string.IsNullOrEmpty(k?.GlobalId) || k.PlayedUnix > 0) return;
                k.PlayedUnix = Math.Max(1, nowUnix);
                if (!JsonFileStore.Save(KmhDataPaths.KnownIdentitiesFile, f))
                    ServerLog.Warn("Global: could not write the known-identity list; it is held in memory until the next verified join.");
            }
        }

        public static bool HasPlayed(string username)
        {
            if (string.IsNullOrWhiteSpace(username)) return false;
            lock (_lock) return File_.ByUsername.TryGetValue(username, out KnownIdentity k) && !string.IsNullOrEmpty(k?.GlobalId) && k.PlayedUnix > 0;
        }

        // The one name per Global account that ranks: its most recently verified that has played here, ties to the first by
        // ordinal order. A signed-in account whose game this server never saw running ranks nowhere.
        public static Func<string, bool> PrimaryNames()
        {
            var newest = new Dictionary<string, (string Name, long Seen)>(StringComparer.Ordinal);
            lock (_lock)
                foreach (KeyValuePair<string, KnownIdentity> kv in File_.ByUsername)
                {
                    string id = kv.Value?.GlobalId ?? "";
                    if (id.Length == 0 || kv.Value.PlayedUnix <= 0) continue;
                    if (!newest.TryGetValue(id, out var cur) || kv.Value.SeenUnix > cur.Seen
                        || kv.Value.SeenUnix == cur.Seen && string.CompareOrdinal(kv.Key, cur.Name) < 0)
                        newest[id] = (kv.Key, kv.Value.SeenUnix);
                }
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in newest.Values) names.Add(v.Name);
            return name => name != null && names.Contains(name);
        }

        // A new key at most daily, written with the daily refresh; null when the account's game already holds a current one.
        // heldHash is the stored form of the key the verified game holds ("" for none); an older client sends null and keeps
        // the daily rule. A game without the current key (another computer, a reinstall) gets one now, retiring the old copy.
        public static string IssueResumeKey(string username, long nowUnix, string heldHash = null)
        {
            if (string.IsNullOrWhiteSpace(username)) return null;
            lock (_lock)
            {
                KnownIdentityFile f = File_;
                if (!f.ByUsername.TryGetValue(username, out KnownIdentity k) || string.IsNullOrEmpty(k?.GlobalId)) return null;
                bool current = !string.IsNullOrEmpty(k.ResumeHash) && nowUnix - k.ResumeIssuedUnix < RefreshSeconds;
                if (current && (heldHash == null || HoldsCurrent(k.ResumeHash, heldHash))) return null;
                string key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                k.ResumeHash = HashKey(key);
                k.ResumeIssuedUnix = nowUnix;
                if (!JsonFileStore.Save(KmhDataPaths.KnownIdentitiesFile, f))
                    ServerLog.Warn("Global: could not write the known-identity list; it is held in memory until the next verified join.");
                return key;
            }
        }

        public static bool ResumeMatches(string username, string key)
        {
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(key) || key.Length > 128) return false;
            lock (_lock)
            {
                if (!File_.ByUsername.TryGetValue(username, out KnownIdentity k) || string.IsNullOrEmpty(k?.ResumeHash)) return false;
                return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(HashKey(key)), System.Text.Encoding.ASCII.GetBytes(k.ResumeHash));
            }
        }

        private static bool HoldsCurrent(string stored, string held)
            => held.Length == stored.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                   System.Text.Encoding.ASCII.GetBytes(held.ToLowerInvariant()), System.Text.Encoding.ASCII.GetBytes(stored));

        internal static string HashKeyForTest(string key) => HashKey(key);

        private static string HashKey(string key)
            => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("kmh.resume.v1:" + key))).ToLowerInvariant();

        private static void EvictOldestLocked(KnownIdentityFile f)
        {
            string oldest = null; long at = long.MaxValue;
            foreach (KeyValuePair<string, KnownIdentity> kv in f.ByUsername)
                if (kv.Value == null || kv.Value.SeenUnix < at) { oldest = kv.Key; at = kv.Value?.SeenUnix ?? long.MinValue; }
            if (oldest != null) f.ByUsername.Remove(oldest);
        }

        internal static void ResetForTest() { lock (_lock) _file = new KnownIdentityFile(); }
    }
}
