using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Features.Reputation
{
    internal static class ReputationHandler
    {
        public static void Register()
        {
            KmhRouter.RegisterHandler(KmhProtocol.Kind.ReputationRequest, (c, e) => SendSnapshotTo(c));
        }

        public static void SendSnapshotTo(ServerClient client)
        {
            if (client == null) return;
            Dto.ReputationSnapshot snap = ClientSnapshot();
            bool sent = KmhRouter.SendTo(client, KmhProtocol.Kind.ReputationSnapshot, snap);
            NoteSent(sent ? KeyOf(snap) : null);
        }

        private static Dto.ReputationSnapshot ClientSnapshot()
            => Leaderboards.LeaderboardEngine.ForClients(ReputationStore.BuildSnapshot(), Leaderboards.LeaderboardEngine.BannedNow());

        // Every quest action asks for a broadcast, and most move nobody's score: the list every client holds is skipped.
        private static readonly object _heldGate = new object();
        private static string _allHold;
        internal static int BroadcastsForTest;

        internal static string KeyOf(Dto.ReputationSnapshot s)
        {
            var sb = new System.Text.StringBuilder();
            foreach (Dto.ReputationEntryDto e in s?.Entries ?? new System.Collections.Generic.List<Dto.ReputationEntryDto>())
                if (e != null) sb.Append(e.Username).Append('\u0001').Append(e.Score).Append('\u0001').Append(e.Tier).Append('\n');
            return sb.ToString();
        }

        // After the send: a reply built before a broadcast can land after it, so anything else sent means not all hold it.
        internal static void NoteSent(string key)
        {
            lock (_heldGate) if (_allHold != key) _allHold = null;
        }

        internal static void ForgetHeldForTest() { lock (_heldGate) _allHold = null; }

        public static void BroadcastSnapshot()
        {
            Dto.ReputationSnapshot snap = ClientSnapshot();
            string key = KeyOf(snap);
            lock (_heldGate)
            {
                if (_allHold == key) return;
                _allHold = key;
            }
            System.Threading.Interlocked.Increment(ref BroadcastsForTest);
            var to = new System.Collections.Generic.List<ServerClient>();
            foreach (ServerClient c in Network.ServerClients.Keys)
            {
                if (c == null || !c.IsVerified) continue;
                if (string.IsNullOrEmpty(c.GetData<UserFile>()?.Username)) continue;
                to.Add(c);
            }
            int sent = KmhRouter.SendToMany(to, KmhProtocol.Kind.ReputationSnapshot, snap);
            NoteSent(sent == to.Count ? key : null);
        }
    }
}
