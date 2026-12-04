using System;
using System.Collections.Generic;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Persistence;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Features.Global
{
    internal sealed class NetworkBanEntry
    {
        public string UserId { get; set; } = "";
        // Kept as Global sends it; a game server never learns a player's Steam id, so nothing matches on it.
        public long   SteamId64 { get; set; }
        public string Reason { get; set; } = "";
        // 0 is permanent. Compared against the clock at admission, never at write time.
        public long   UntilUnix { get; set; }
    }

    internal sealed class NetworkBanFile
    {
        public int SchemaVersion { get; set; } = 1;
        public string UpdatedUtc { get; set; } = "";
        public List<NetworkBanEntry> Bans { get; set; } = new List<NetworkBanEntry>();
    }

    // On disk so a restart, or a Global outage, does not quietly re-admit everybody.
    internal static class KmhNetworkBans
    {
        private static readonly object _lock = new object();
        private static NetworkBanFile _file;

        private static NetworkBanFile File_
        {
            get
            {
                lock (_lock)
                {
                    if (_file != null) return _file;
                    _file = JsonFileStore.TryLoad(KmhDataPaths.NetworkBansFile, out NetworkBanFile loaded) && loaded != null
                          ? loaded : new NetworkBanFile();
                    _file.Bans = _file.Bans ?? new List<NetworkBanEntry>();
                    return _file;
                }
            }
        }

        public static void Reload() { lock (_lock) _file = null; }

        public static int Count { get { lock (_lock) return File_.Bans.Count; } }

        // Absent (older Global) keeps what is held; an explicit null means this server may no longer hold the list.
        public static void OnHeartbeatResponse(JToken token)
        {
            JArray arr = token as JArray;
            if (arr == null && !(token != null && token.Type == JTokenType.Null)) return;

            List<NetworkBanEntry> fresh = new List<NetworkBanEntry>();
            foreach (JToken t in arr ?? new JArray())
            {
                if (!(t is JObject o)) continue;
                string id = (string)o["user_id"] ?? "";
                long steam = (long?)o["steam_id64"] ?? 0;
                if (id.Length == 0 && steam == 0) continue;
                fresh.Add(new NetworkBanEntry
                {
                    UserId = id,
                    SteamId64 = steam,
                    Reason = (string)o["reason"] ?? "",
                    UntilUnix = (long?)o["until"] ?? 0,
                });
            }

            lock (_lock)
            {
                int before = File_.Bans.Count;
                // Every heartbeat carries the list; an unchanged one is not worth a durable write each time.
                if (Same(File_.Bans, fresh)) return;
                _file.Bans = fresh;
                _file.UpdatedUtc = DateTime.UtcNow.ToString("o");
                if (!JsonFileStore.Save(KmhDataPaths.NetworkBansFile, _file))
                    ServerLog.Warn("Global: the network ban list could not be written; it is held in memory only.");
                if (before != fresh.Count)
                    ServerLog.Info($"Global: network ban list updated ({fresh.Count} account(s)).");
            }
        }

        public static NetworkBanEntry Find(string playerGlobalId, long nowUnix)
        {
            if (string.IsNullOrEmpty(playerGlobalId)) return null;
            lock (_lock)
            {
                foreach (NetworkBanEntry b in File_.Bans)
                {
                    if (b == null || !string.Equals(b.UserId, playerGlobalId, StringComparison.Ordinal)) continue;
                    // A lapsed entry says nothing about a later one for the same player.
                    if (b.UntilUnix != 0 && nowUnix >= b.UntilUnix) continue;
                    return b;
                }
                return null;
            }
        }

        private static bool Same(List<NetworkBanEntry> a, List<NetworkBanEntry> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (a[i] == null || a[i].UserId != b[i].UserId || a[i].SteamId64 != b[i].SteamId64
                    || a[i].Reason != b[i].Reason || a[i].UntilUnix != b[i].UntilUnix) return false;
            return true;
        }

        internal static void ResetForTest() { lock (_lock) _file = new NetworkBanFile(); }
    }
}
