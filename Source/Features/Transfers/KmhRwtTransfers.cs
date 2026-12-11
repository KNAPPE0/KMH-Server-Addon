using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Persistence;
using KMHServerAddon.SubProtocol;
using KMHServerAddon.SubProtocol.Patches;
using Newtonsoft.Json;

namespace KMHServerAddon.Features.Transfers
{
    internal sealed class RwtTransferRecord
    {
        [JsonProperty("id")]      public string Id { get; set; } = "";
        [JsonProperty("kind")]    public string Kind { get; set; } = "";
        [JsonProperty("from")]    public string From { get; set; } = "";
        [JsonProperty("to")]      public string To { get; set; } = "";
        [JsonProperty("hash")]    public string Hash { get; set; } = "";
        [JsonProperty("counter")] public string CounterHash { get; set; } = "";
        [JsonProperty("state")]   public string State { get; set; } = "";
        [JsonProperty("things")]  public int Things { get; set; }
        [JsonProperty("pawns")]   public int Pawns { get; set; }
        [JsonProperty("payload")] public string Payload { get; set; }
        [JsonProperty("tries")]   public int Tries { get; set; }
        // The sender's session that must save before the gift moves on; a gift held for a session that ended goes nowhere.
        [JsonProperty("session")] public int Session { get; set; }
        // The sender's save file: one written after the hold no longer has the things, even if the release never ran.
        [JsonProperty("save")]    public string SenderSave { get; set; }
        [JsonProperty("returned")] public bool ToSender { get; set; }
        [JsonProperty("silver")]  public int Silver { get; set; }
        // When the receiving game said it was placing a market delivery; a save written after that holds it.
        [JsonProperty("placing")] public long PlacingAt { get; set; }
        [JsonProperty("created")] public long Created { get; set; }
        [JsonProperty("updated")] public long Updated { get; set; }

        internal RwtTransferRecord Clone() => (RwtTransferRecord)MemberwiseClone();
    }

    // RWT routes a transfer and keeps nothing: a partner who leaves strands the other side with its things already destroyed,
    // and a gift is confirmed to its sender before anyone holds it. The journal answers for whoever left.
    internal static class KmhRwtTransfers
    {
        internal const int Gift = 0, Trade = 1, Rebound = 2, Pod = 3;
        internal const int Request = 0, Accept = 1, Reject = 2, ReRequest = 3, ReAccept = 4, ReReject = 5, Recover = 6;
        internal const string Relayed = "relayed", Held = "held", Placed = "placed", Returned = "returned", Undelivered = "undelivered",
                              Unconfirmed = "unconfirmed", Asked = "asked", Countered = "countered", Rejected = "rejected", Completed = "completed",
                              BackToSender = "back-to-sender", BackToReceiver = "back-to-receiver", Abandoned = "abandoned",
                              AwaitingSave = "awaiting-save", SenderUnsaved = "sender-unsaved",
                              Placing = "placing", Restored = "restored", Owed = "owed", Paid = "paid";
        internal const string MarketPay = "market-pay", MarketSale = "market-sale", MarketOwed = "market-owed";
        private const long MaxPayloadBytes = 64L * 1024 * 1024;
        private static readonly TimeSpan KeepOwed = TimeSpan.FromDays(30), KeepClosed = TimeSpan.FromDays(7);

        private sealed class PersistedState
        {
            [JsonProperty("next")]      public long Next { get; set; } = 1;
            [JsonProperty("transfers")] public List<RwtTransferRecord> Transfers { get; set; } = new List<RwtTransferRecord>();
        }

        private static readonly object _lock = new object();
        private static readonly object _writeLock = new object();
        private static readonly List<RwtTransferRecord> _all = new List<RwtTransferRecord>();
        private static long _next = 1;
        internal static Func<long> NowForTest;
        private static long Now => NowForTest?.Invoke() ?? DateTime.UtcNow.Ticks;

        internal static bool IsOwedGift(RwtTransferRecord r) => (r.Kind == "gift" || r.Kind == "pod") && (r.State == Relayed || r.State == Held || r.State == Undelivered);
        internal static bool IsMarket(RwtTransferRecord r) => r.Kind == MarketPay || r.Kind == MarketSale || r.Kind == MarketOwed;
        private static bool Closed(RwtTransferRecord r) => r.State == Placed || r.State == Returned || r.State == Unconfirmed || r.State == Rejected
                                                         || r.State == Completed || r.State == BackToSender || r.State == BackToReceiver || r.State == Abandoned
                                                         || r.State == SenderUnsaved || r.State == Restored || r.State == Paid;

        public static void LoadFromDisk()
        {
            if (!JsonFileStore.TryLoad(KmhDataPaths.RwtTransfersFile, out PersistedState s) || s == null) return;
            lock (_lock)
            {
                _all.Clear();
                if (s.Transfers != null) _all.AddRange(s.Transfers.Where(r => r != null));
                _next = Math.Max(1, s.Next);
            }
            (int unsaved, int saved) = ExpireHeldForSave();
            if (unsaved > 0) ServerLog.Info($"Transfers: {unsaved} gift(s) whose senders never saved before the last stop were not delivered; those senders' saves still hold the things.");
            if (saved > 0) ServerLog.Info($"Transfers: {saved} gift(s) whose senders saved just before the last stop are owed to their receivers.");
            int owed = Count(IsOwedGift);
            if (owed > 0) ServerLog.Info($"Transfers: {owed} RimWorld Together gift(s) still owed to players from an earlier run - they are offered again when those players load in.");
        }

        // Sessions do not survive a restart, so nothing can still be waiting for one to save.
        internal static (int Unsaved, int Saved) ExpireHeldForSave()
        {
            int unsaved = 0, saved = 0;
            lock (_lock)
            {
                foreach (RwtTransferRecord r in _all.Where(r => r.State == AwaitingSave && !IsMarket(r)).ToList())
                {
                    if (SavedSinceHold(r)) { r.State = Undelivered; saved++; }
                    else { r.State = SenderUnsaved; r.Payload = null; unsaved++; }
                    r.Updated = Now;
                }
            }
            if (unsaved + saved > 0) SaveToDisk();
            return (unsaved, saved);
        }

        // RWT writes the save before Colony Nexus sees it, so a stop in between leaves only the file to say it happened.
        internal static bool SavedSinceHold(RwtTransferRecord r) => SavedSince(r, r?.Created ?? 0);

        internal static bool SavedSince(RwtTransferRecord r, long since)
        {
            try { return r != null && since > 0 && !string.IsNullOrEmpty(r.SenderSave) && System.IO.File.Exists(r.SenderSave) && System.IO.File.GetLastWriteTimeUtc(r.SenderSave).Ticks > since; }
            catch (Exception) { return false; }
        }

        public static bool SaveToDisk()
        {
            lock (_writeLock)
            {
                var s = new PersistedState();
                long seq;
                lock (_lock) { s.Next = _next; s.Transfers = _all.Select(Copy).ToList(); seq = JsonFileStore.NextSequence(); }
                return JsonFileStore.Save(KmhDataPaths.RwtTransfersFile, s, seq);
            }
        }

        private static RwtTransferRecord Copy(RwtTransferRecord r) => r.Clone();

        internal static int Count(Func<RwtTransferRecord, bool> which) { lock (_lock) return _all.Count(which); }
        internal static List<RwtTransferRecord> Snapshot() { lock (_lock) return _all.Select(Copy).ToList(); }
        // v1.4.0 does not read the journal: going back to it leaves every record listed here undelivered.
        internal static List<RwtTransferRecord> Unsettled() { lock (_lock) return _all.Where(r => !Closed(r)).Select(Copy).ToList(); }

        // Setup's rollback, with the server stopped: unsettled records in a server folder's journal; -1 when it cannot be read.
        internal static int UnsettledIn(string serverDir)
            => UnsettledIdsIn(System.IO.Path.Combine(serverDir, KmhDataPaths.FolderName, "Transfers", "Rwt.json"))?.Count ?? -1;

        // A journal file read without loading it; empty when there is none, null when it cannot be read.
        internal static HashSet<string> UnsettledIdsIn(string file)
        {
            if (!System.IO.File.Exists(file)) return new HashSet<string>(StringComparer.Ordinal);
            try
            {
                List<RwtTransferRecord> all = JsonConvert.DeserializeObject<PersistedState>(System.IO.File.ReadAllText(file))?.Transfers;
                return all == null ? null : new HashSet<string>(all.Where(r => r != null && !Closed(r)).Select(r => r.Id ?? ""), StringComparer.Ordinal);
            }
            catch (Exception) { return null; }
        }
        internal static void ResetForTest() { lock (_lock) { _all.Clear(); _next = 1; } }

        // Same bytes, same digest as the client's KmhManifestHash: an acknowledgement names a transfer without sending it back.
        internal static string ManifestHash(IList<string> things, IList<string> pawns)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] zero = { 0 };
                void Block(string s) { byte[] b = Encoding.UTF8.GetBytes(s); sha.TransformBlock(b, 0, b.Length, null, 0); }
                Block("T" + (things?.Count ?? 0) + "\n");
                if (things != null) foreach (string s in things) { Block(s ?? ""); sha.TransformBlock(zero, 0, 1, null, 0); }
                Block("P" + (pawns?.Count ?? 0) + "\n");
                if (pawns != null) foreach (string s in pawns) { Block(s ?? ""); sha.TransformBlock(zero, 0, 1, null, 0); }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                var sb = new StringBuilder(32);
                for (int i = 0; i < 16; i++) sb.Append(sha.Hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        internal static RwtTransferRecord Open(string kind, string from, string to, string hash, int things, int pawns, byte[] payload, string state, int session = 0, string senderSave = null, int silver = 0)
        {
            var r = new RwtTransferRecord { Kind = kind, From = from ?? "", To = to ?? "", Hash = hash ?? "", Things = things, Pawns = pawns,
                                            State = state, Payload = payload == null ? null : Convert.ToBase64String(payload), Session = session, SenderSave = senderSave,
                                            Silver = silver };
            lock (_lock)
            {
                r.Id = KmhServerIdentity.Id + ":" + (_next++).ToString("x");
                r.Created = r.Updated = Now;
                _all.Add(r);
                PruneLocked();
            }
            SaveToDisk();
            return r;
        }

        // The newest open record that matches; null when nothing in the journal does.
        internal static RwtTransferRecord Move(Func<RwtTransferRecord, bool> match, string state, bool dropPayload, Action<RwtTransferRecord> also = null)
        {
            RwtTransferRecord hit;
            lock (_lock)
            {
                hit = _all.LastOrDefault(r => !Closed(r) && match(r));
                if (hit == null) return null;
                hit.State = state;
                hit.Updated = Now;
                if (dropPayload) hit.Payload = null;
                also?.Invoke(hit);
                hit = Copy(hit);
            }
            SaveToDisk();
            return hit;
        }

        internal static List<RwtTransferRecord> Take(Func<RwtTransferRecord, bool> match)
        {
            lock (_lock) return _all.Where(r => !Closed(r) && match(r)).Select(Copy).ToList();
        }

        // Closed records keep a week as evidence; owed gifts keep a month; payloads beyond the cap go oldest first.
        private static void PruneLocked()
        {
            long now = Now;
            // Market money and listings stay until they are settled: dropping one would lose a payment or an item.
            _all.RemoveAll(r => (Closed(r) && now - r.Updated > KeepClosed.Ticks) || (!Closed(r) && !IsMarket(r) && now - r.Updated > KeepOwed.Ticks));
            long total = _all.Sum(r => (long)(r.Payload?.Length ?? 0));
            foreach (RwtTransferRecord r in _all.Where(x => x.Payload != null && !IsMarket(x)).OrderBy(x => x.Updated).ToList())
            {
                if (total <= MaxPayloadBytes * 4 / 3) break;
                total -= r.Payload.Length;
                r.Payload = null;
                if (IsOwedGift(r)) r.State = Unconfirmed;
                ServerLog.Warn($"Transfers: the journal is over its size cap; dropped the stored copy of {r.Kind} {r.Id} from {r.From} to {r.To}.");
            }
        }

        public static void Register()
        {
            KmhRouter.RegisterHandler(KmhProtocol.Kind.RwtTransferAck, OnAck);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.RwtTransferReady, OnReady);
        }

        // Identity is the session's; the client names only the transfer and what it did with it.
        private static void OnAck(ServerClient client, KmhEnvelope env)
        {
            string user = client?.GetData<UserFile>()?.Username;
            string hash = env?.GetString("h") ?? "";
            string outcome = env?.GetString("o") ?? "";
            if (string.IsNullOrEmpty(user) || hash.Length != 32) return;
            string state = outcome == "placed" ? Placed : outcome == "returned" ? Returned : outcome == "held" ? Held : null;
            if (state == null) return;
            Move(r => IsOwedGift(r) && r.To == user && r.Hash == hash, state, dropPayload: state != Held);
        }

        private static void OnReady(ServerClient client, KmhEnvelope env)
        {
#if RWT_RT
            string user = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(user) || !KmhHandshakeHandler.ClientDeclares(client, KmhClientCapabilities.RwtTransfers)) return;
            foreach (RwtTransferRecord r in Take(x => IsOwedGift(x) && x.To == user && x.Payload != null))
            {
                if (!Patch_PM_Transfers_Journal.Redeliver(client, r)) continue;
                Move(x => x.Id == r.Id, Relayed, dropPayload: false, also: x => x.Tries++);
                ServerLog.Info($"Transfers: offered {user} again a {r.Kind} from {r.From} they never confirmed ({r.Things} stack(s), {r.Pawns} pawn(s)).");
            }
#endif
        }
    }
}
