using System;
using System.Collections.Generic;
using KMHServerAddon.Diagnostics;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Features.Global
{
    // Global's developer accounts from the heartbeat, held in memory only: a Global that sends none clears the list.
    internal static class KmhDevelopers
    {
        private static readonly object _lock = new object();
        private static HashSet<string> _ids = new HashSet<string>(StringComparer.Ordinal);

        public static int Count { get { lock (_lock) return _ids.Count; } }

        public static void OnHeartbeatResponse(JToken token)
        {
            HashSet<string> fresh = new HashSet<string>(StringComparer.Ordinal);
            if (token is JArray arr)
                foreach (JToken t in arr)
                    if (t is JObject o && (string)o["user_id"] is string id && id.Length > 0) fresh.Add(id);
            lock (_lock)
            {
                if (fresh.SetEquals(_ids)) return;
                _ids = fresh;
            }
            ServerLog.Info($"Global: {fresh.Count} Colony Nexus developer account(s) to mark in chat.");
        }

        // Only a session Global's ticket verified names an account; a name alone never does.
        public static bool Is(ServerClient client)
        {
            string id = KmhVerifiedPlayers.IdFor(client);
            if (id.Length == 0) return false;
            lock (_lock) return _ids.Contains(id);
        }

        internal static void SetForTest(IEnumerable<string> ids)
        {
            lock (_lock) _ids = new HashSet<string>(ids ?? Array.Empty<string>(), StringComparer.Ordinal);
        }
    }
}
