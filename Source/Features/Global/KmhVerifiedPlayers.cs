using System;
using System.Collections.Generic;

namespace KMHServerAddon.Features.Global
{
    // Keyed on the exact ServerClient, never the username: the player may already be back on a new session.
    internal static class KmhVerifiedPlayers
    {
        private static readonly object _lock = new object();
        private static readonly Dictionary<ServerClient, string> _byClient = new Dictionary<ServerClient, string>();

        // Empty when this session has not proven anything, which is never the same as "not banned".
        public static string IdFor(ServerClient client)
        {
            if (client == null) return "";
            lock (_lock) return _byClient.TryGetValue(client, out string id) ? id : "";
        }

        // The ticket's nonce, cut to the tag Global keeps, so a heartbeat names this session without naming the player.
        public const int SessionTagLength = 16;
        private static readonly Dictionary<ServerClient, string> _tags = new Dictionary<ServerClient, string>();

        // Returns another live session already verified as the same player, which the caller replaces: one player, one session.
        public static ServerClient Record(ServerClient client, string playerGlobalId, string username, string ticketNonce = "")
        {
            if (client == null || string.IsNullOrEmpty(playerGlobalId)) return null;
            lock (_lock)
            {
                ServerClient other = null;
                foreach (KeyValuePair<ServerClient, string> kv in _byClient)
                    if (!ReferenceEquals(kv.Key, client) && kv.Value == playerGlobalId) { other = kv.Key; break; }
                if (other != null) { _byClient.Remove(other); _tags.Remove(other); }
                _byClient[client] = playerGlobalId;
                string tag = (ticketNonce ?? "").ToLowerInvariant();
                if (tag.Length >= SessionTagLength) _tags[client] = tag.Substring(0, SessionTagLength);
                return other;
            }
        }

        // Only well-formed tags: one bad entry would get the whole heartbeat refused.
        public static List<string> SessionTags(int max)
        {
            var tags = new List<string>();
            lock (_lock)
                foreach (string t in _tags.Values)
                {
                    if (tags.Count >= max) break;
                    if (IsTag(t)) tags.Add(t);
                }
            return tags;
        }

        internal static bool IsTag(string t)
        {
            if (t == null || t.Length != SessionTagLength) return false;
            foreach (char c in t) if (!(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')) return false;
            return true;
        }

        public static void Forget(ServerClient client)
        {
            if (client == null) return;
            lock (_lock) { _byClient.Remove(client); _unverified.Remove(client); _sessionNonces.Remove(client); _tags.Remove(client); }
            PlayerStats.KmhGameplayEvidence.Forget(client);
        }

        // Each live session's save clock, never a name; a session with none read yet is left out.
        public static List<string> SessionSaves(int max, long nowUtcTicks)
        {
            List<KeyValuePair<ServerClient, string>> sessions;
            lock (_lock) sessions = new List<KeyValuePair<ServerClient, string>>(_tags);
            var saves = new List<string>();
            foreach (KeyValuePair<ServerClient, string> kv in sessions)
            {
                if (saves.Count >= max) break;
                if (IsTag(kv.Value) && PlayerStats.KmhGameplayEvidence.SaveEntry(kv.Key, nowUtcTicks) is string e) saves.Add(kv.Value + ":" + e);
            }
            return saves;
        }

        // Global named these sessions' tickets as replaced by a newer sign-in of the same account, anywhere.
        public static List<ServerClient> TakeSuperseded(IEnumerable<string> tags)
        {
            var gone = new List<ServerClient>();
            if (tags == null) return gone;
            var want = new HashSet<string>(StringComparer.Ordinal);
            foreach (string t in tags) if (IsTag(t)) want.Add(t);
            if (want.Count == 0) return gone;
            lock (_lock)
            {
                foreach (KeyValuePair<ServerClient, string> kv in _tags)
                    if (want.Contains(kv.Value)) gone.Add(kv.Key);
                foreach (ServerClient c in gone) { _byClient.Remove(c); _tags.Remove(c); }
            }
            foreach (ServerClient c in gone) PlayerStats.KmhGameplayEvidence.Forget(c);
            return gone;
        }

        // One per session, sent in its hello; Global signs it into a v2 ticket, so a ticket asked for elsewhere never fits.
        private static readonly Dictionary<ServerClient, string> _sessionNonces = new Dictionary<ServerClient, string>();

        public static string SessionNonceFor(ServerClient client)
        {
            if (client == null) return "";
            lock (_lock)
            {
                if (_sessionNonces.TryGetValue(client, out string n)) return n;
                n = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                _sessionNonces[client] = n;
                return n;
            }
        }

        // Empty when this session was never sent one, which no v2 ticket can match.
        public static string SessionNonceIfSent(ServerClient client)
        {
            if (client == null) return "";
            lock (_lock) return _sessionNonces.TryGetValue(client, out string n) ? n : "";
        }


        // Wording only: grants and refuses nothing, so a lying client changes only the sentence it is shown.
        public const string SignedOut = "signed_out", LocalAddress = "local_address", OtherAddress = "other_address",
                            Unconfirmed = "unconfirmed", TicketRefused = "ticket_refused";
        private static readonly Dictionary<ServerClient, string> _unverified = new Dictionary<ServerClient, string>();

        public static void NoteUnverified(ServerClient client, string why)
        {
            if (client == null) return;
            switch (why)
            {
                case SignedOut: case LocalAddress: case OtherAddress: case Unconfirmed: case TicketRefused: break;
                default: why = Unconfirmed; break;
            }
            lock (_lock) _unverified[client] = why;
        }

        public static string UnverifiedWhy(ServerClient client)
        {
            if (client == null) return "";
            lock (_lock) return _unverified.TryGetValue(client, out string why) ? why : "";
        }

        internal static void ResetForTest()
        {
            lock (_lock) { _byClient.Clear(); _unverified.Clear(); _sessionNonces.Clear(); _tags.Clear(); }
        }
    }
}
