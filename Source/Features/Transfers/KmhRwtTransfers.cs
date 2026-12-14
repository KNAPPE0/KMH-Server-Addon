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
        // When the counter-offer left its owner's colony, and where that owner's save is written.
        [JsonProperty("counterAt")] public long CounterAt { get; set; }
        [JsonProperty("counterSave")] public string CounterSave { get; set; }
        [JsonProperty("state")]   public string State { get; set; } = "";
        [JsonProperty("things")]  public int Things { get; set; }
        [JsonProperty("pawns")]   public int Pawns { get; set; }
        [JsonProperty("payload")] public string Payload { get; set; }
        // A countered trade's original offer: the sender gets it back if the one who countered leaves.
        [JsonProperty("offer")]   public string Offer { get; set; }
        [JsonProperty("tries")]   public int Tries { get; set; }
        // The sender's session that must save before the gift moves on; a gift held for a session that ended goes nowhere.
        [JsonProperty("session")] public int Session { get; set; }
        // The sender's save file: one written after the hold no longer has the things, even if the release never ran.
        [JsonProperty("save")]    public string SenderSave { get; set; }
        [JsonProperty("returned")] public bool ToSender { get; set; }
        // Sent to its current receiver at least once; null on records older than this field, so treated as sent.
        [JsonProperty("offered")] public bool? Offered { get; set; }
        // The receiver's session an announced gift was sent to: one sent to a session since replaced is not known to have arrived.
        [JsonProperty("sentTo")]  public int SentSession { get; set; }
        [JsonProperty("silver")]  public int Silver { get; set; }
        // When the receiving game said it was placing a market delivery; a save written after that holds it.
        [JsonProperty("placing")] public long PlacingAt { get; set; }
        // A trade answer on its way: whose game confirms it after a save, the state it then closes in, and, unconfirmed,
        // whether the copy is that player's own (owed back like any returned give) and when it left their colony.
        [JsonProperty("settleTo")] public string SettleTo { get; set; }
        [JsonProperty("settleSession")] public int SettleSession { get; set; }
        [JsonProperty("settleFinal")] public string SettleFinal { get; set; }
        [JsonProperty("settleHash")] public string SettleHash { get; set; }
        [JsonProperty("settleOwn")] public bool SettleOwn { get; set; }
        [JsonProperty("settleSave")] public string SettleSave { get; set; }
        [JsonProperty("settleSince")] public long SettleSince { get; set; }
        // When this copy last went to its game; a confirmation waiting for a save from that session, and the state it then closes in.
        [JsonProperty("sentAt")]  public long SentAt { get; set; }
        [JsonProperty("ackAs")]   public string AckAs { get; set; }
        [JsonProperty("ackSession")] public int AckSession { get; set; }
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
                              Placing = "placing", Restored = "restored", Owed = "owed", Paid = "paid", Settling = "settling";
        internal const string MarketPay = "market-pay", MarketSale = "market-sale", MarketOwed = "market-owed";
        private const long MaxPayloadBytes = 64L * 1024 * 1024;
        private static readonly TimeSpan KeepOwed = TimeSpan.FromDays(30), KeepClosed = TimeSpan.FromDays(7);
        internal static long CapForTest;
        // Stored as base64; one sender may fill a quarter, so a single player cannot close transfers for everyone.
        internal static long StoreCap => CapForTest > 0 ? CapForTest : MaxPayloadBytes * 4 / 3;
        private static bool _nearCap;

        private sealed class PersistedState
        {
            [JsonProperty("next")]      public long Next { get; set; } = 1;
            [JsonProperty("transfers")] public List<RwtTransferRecord> Transfers { get; set; } = new List<RwtTransferRecord>();
            [JsonProperty("force")]     public List<string> Force { get; set; } = new List<string>();
            [JsonProperty("forceGen")]  public Dictionary<string, long> ForceGen { get; set; }
        }

        private static readonly object _lock = new object();
        private static readonly object _writeLock = new object();
        private static readonly List<RwtTransferRecord> _all = new List<RwtTransferRecord>();
        private static long _next = 1;
        // Players whose next load must be the server's copy, each with the generation of its latest reason: it stays until a
        // save comes from a session that was sent that generation, so a load that never happened is forced again.
        private static readonly Dictionary<string, long> _force = new Dictionary<string, long>(StringComparer.Ordinal);
        private static long _forceNext;
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ServerClient, System.Runtime.CompilerServices.StrongBox<long>> _sentCopy
            = new System.Runtime.CompilerServices.ConditionalWeakTable<ServerClient, System.Runtime.CompilerServices.StrongBox<long>>();
        // When each session's latest save landed: RWT uploads it on its own connection, so a confirmation can arrive first.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ServerClient, System.Runtime.CompilerServices.StrongBox<long>> _savedAt
            = new System.Runtime.CompilerServices.ConditionalWeakTable<ServerClient, System.Runtime.CompilerServices.StrongBox<long>>();
        internal static long Boot = DateTime.UtcNow.Ticks;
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
                // Sessions do not survive a restart: an unbacked confirmation is asked for again at the next load.
                foreach (RwtTransferRecord r in _all) r.AckAs = null;
                _next = Math.Max(1, s.Next);
                _force.Clear();
                if (s.Force != null) foreach (string u in s.Force.Where(u => !string.IsNullOrEmpty(u))) _force[u] = 1;
                if (s.ForceGen != null) foreach (KeyValuePair<string, long> f in s.ForceGen.Where(f => !string.IsNullOrEmpty(f.Key))) _force[f.Key] = Math.Max(1, f.Value);
                _forceNext = _force.Count == 0 ? 0 : _force.Values.Max();
            }
            (int unsaved, int saved) = ExpireHeldForSave();
            if (unsaved > 0) ServerLog.Info($"Transfers: {unsaved} gift(s) whose senders never saved before the last stop were not delivered; those senders' saves still hold the things, and their next load uses the server's copy.");
            int trades = EndTradesFromLastRun();
            if (trades > 0) ServerLog.Info($"Transfers: {trades} trade(s) left open by the last stop were closed; each side is owed back what it had out, and loads the server's copy next.");
            if (trades < 0) ServerLog.Warn("Transfers: trades left open by the last stop stay open: RWT's save step is not hooked, so their things cannot be owed back yet.");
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
                    else { r.State = SenderUnsaved; r.Payload = null; ForceLocked(r.From); unsaved++; }
                    r.Updated = Now;
                }
            }
            if (unsaved + saved > 0) SaveToDisk();
            return (unsaved, saved);
        }

        // Both sides' games lost their open trade with the connection: each is owed back what it had out, as if it had left.
        // -1 while that cannot be done yet; the trades then stay open for the next start.
        internal static int EndTradesFromLastRun()
        {
#if RWT_RT
            List<RwtTransferRecord> open = Take(r => r.Kind == "trade" && (r.State == Asked || r.State == Countered || r.State == Settling));
            if (open.Count == 0) return 0;
            if (!Patch_PM_Transfers_Journal.CanReturn) return -1;
            int n = 0;
            foreach (RwtTransferRecord r in open)
            {
                var owed = new List<RwtTransferRecord>();
                var force = new List<string>();
                if (r.State == Settling) Patch_PM_Transfers_Journal.Unsettled(r, owed, force);
                else
                {
                    Patch_PM_Transfers_Journal.OweBack(r.From, r.State == Countered ? r.Offer : r.Payload, r.SenderSave, r.Created, owed, force);
                    if (r.State == Countered) Patch_PM_Transfers_Journal.OweBack(r.To, r.Payload, r.CounterSave, r.CounterAt, owed, force);
                }
                if (Close(r.Id, r.State, r.State == Settling ? r.SettleFinal ?? Abandoned : Abandoned, owed, force) != null) n++;
            }
            return n;
#else
            return 0;
#endif
        }

        internal static void MarkServerCopy(string user)
        {
            if (string.IsNullOrEmpty(user)) return;
            lock (_lock) ForceLocked(user);
            SaveToDisk();
        }

        // Always a new generation: a reason added after the copy went out must survive the save that copy's session sends.
        private static void ForceLocked(string user) { if (!string.IsNullOrEmpty(user)) _force[user] = ++_forceNext; }

        internal static bool ForcesServerCopy(string user) { lock (_lock) return !string.IsNullOrEmpty(user) && _force.ContainsKey(user); }

        // Tests: whether a forced load was owed, and the slate wiped.
        internal static bool TakeServerCopy(string user)
        {
            if (string.IsNullOrEmpty(user)) return false;
            bool had;
            lock (_lock) had = _force.Remove(user);
            if (had) SaveToDisk();
            return had;
        }

        // The copy goes out now; the session remembers which generation it carried.
        internal static bool ServerCopySent(string user, ServerClient session)
        {
            long gen;
            lock (_lock) { if (string.IsNullOrEmpty(user) || !_force.TryGetValue(user, out gen)) return false; }
            if (session == null) return true;
            lock (_sentCopy) { _sentCopy.Remove(session); _sentCopy.Add(session, new System.Runtime.CompilerServices.StrongBox<long>(gen)); }
            return true;
        }

        // A save from a session that was sent the copy comes from the game that loaded it: only a refused, failed or interrupted
        // load sends none, so those load it again next time.
        internal static bool ServerCopyLoaded(string user, ServerClient session)
        {
            if (string.IsNullOrEmpty(user) || session == null) return false;
            System.Runtime.CompilerServices.StrongBox<long> sent;
            lock (_sentCopy) { if (!_sentCopy.TryGetValue(session, out sent)) return false; _sentCopy.Remove(session); }
            bool cleared;
            lock (_lock) cleared = _force.TryGetValue(user, out long gen) && gen == sent.Value && _force.Remove(user);
            if (cleared) SaveToDisk();
            return cleared;
        }

        // RWT writes the save before Colony Nexus sees it, so a stop in between leaves only the file to say it happened.
        internal static bool SavedSinceHold(RwtTransferRecord r) => SavedSince(r, r?.Created ?? 0);

        internal static bool SavedSince(RwtTransferRecord r, long since) => r != null && SavedSince(r.SenderSave, since);

        internal static bool SavedSince(string save, long since)
        {
            try { return since > 0 && !string.IsNullOrEmpty(save) && System.IO.File.Exists(save) && System.IO.File.GetLastWriteTimeUtc(save).Ticks > since; }
            catch (Exception) { return false; }
        }

        public static bool SaveToDisk()
        {
            lock (_writeLock)
            {
                var s = new PersistedState();
                long seq;
                lock (_lock)
                {
                    s.Next = _next; s.Transfers = _all.Select(Copy).ToList();
                    s.Force = _force.Keys.OrderBy(u => u, StringComparer.Ordinal).ToList();
                    s.ForceGen = new Dictionary<string, long>(_force, StringComparer.Ordinal);
                    seq = JsonFileStore.NextSequence();
                }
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
        internal static void ResetForTest() { lock (_lock) { _all.Clear(); _force.Clear(); _next = 1; _forceNext = 0; } CapForTest = 0; }

        internal static long StoredBytes() { lock (_lock) return StoredLocked(null); }

        private static long StoredLocked(string from) => _all.Where(r => from == null || r.From == from).Sum(r => (long)(r.Payload?.Length ?? 0) + (r.Offer?.Length ?? 0));

        // Refused at the door instead: a copy already stored is never dropped to make room.
        internal static bool HasRoomFor(string from, long rawBytes)
        {
            long add = (Math.Max(0, rawBytes) + 2) / 3 * 4;
            lock (_lock) return StoredLocked(null) + add <= StoreCap && StoredLocked(from ?? "") + add <= StoreCap / 4;
        }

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

        // onlyIfSaved: null and nothing kept when the write fails; the write lock keeps any other writer from storing it meanwhile.
        internal static RwtTransferRecord Open(string kind, string from, string to, string hash, int things, int pawns, byte[] payload, string state, int session = 0, string senderSave = null, int silver = 0, bool onlyIfSaved = false)
        {
            var r = new RwtTransferRecord { Kind = kind, From = from ?? "", To = to ?? "", Hash = hash ?? "", Things = things, Pawns = pawns,
                                            State = state, Payload = payload == null ? null : Convert.ToBase64String(payload), Session = session, SenderSave = senderSave,
                                            Silver = silver, Offered = state == Relayed };
            lock (_writeLock)
            {
                lock (_lock)
                {
                    r.Id = KmhServerIdentity.Id + ":" + (_next++).ToString("x");
                    r.Created = r.Updated = Now;
                    if (state == Relayed) r.SentAt = r.Created;
                    _all.Add(r);
                    PruneLocked();
                }
                if (SaveToDisk() || !onlyIfSaved) return r;
                lock (_lock) _all.Remove(r);
                return null;
            }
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
                hit.AckAs = null;
                if (state == Relayed || state == Settling) hit.SentAt = hit.Updated;
                if (dropPayload) { hit.Payload = null; hit.Offer = null; }
                also?.Invoke(hit);
                if (state == Relayed) hit.Offered = true;
                hit = Copy(hit);
            }
            SaveToDisk();
            return hit;
        }

        internal static List<RwtTransferRecord> Take(Func<RwtTransferRecord, bool> match)
        {
            lock (_lock) return _all.Where(r => !Closed(r) && match(r)).Select(Copy).ToList();
        }

        // Claimed from its state and closed in one write with whatever it owes, so a stop in between neither loses nor repeats a return.
        // Null when the record had already left that state: the caller then does nothing.
        internal static RwtTransferRecord Close(string id, string from, string to, IList<RwtTransferRecord> owed, IList<string> force, Action<RwtTransferRecord> also = null)
        {
            RwtTransferRecord hit;
            lock (_lock)
            {
                hit = _all.LastOrDefault(r => r.Id == id && r.State == from && !Closed(r));
                if (hit == null) return null;
                hit.State = to;
                hit.Updated = Now;
                hit.AckAs = null;
                if (to == Relayed || to == Settling) hit.SentAt = hit.Updated;
                if (Closed(hit)) { hit.Payload = null; hit.Offer = null; }
                also?.Invoke(hit);
                foreach (RwtTransferRecord g in owed ?? new List<RwtTransferRecord>())
                {
                    g.Id = KmhServerIdentity.Id + ":" + (_next++).ToString("x");
                    g.Created = g.Updated = Now;
                    _all.Add(g);
                }
                foreach (string u in force ?? new List<string>()) ForceLocked(u);
                hit = Copy(hit);
            }
            SaveToDisk();
            return hit;
        }

        // Closed records keep a week as evidence, other open ones a month; a stored copy is never dropped while unsettled.
        private static void PruneLocked()
        {
            long now = Now;
            // A receiver who has not come for a month never had it, so it goes back to its sender; one ever sent may sit in their save.
            foreach (RwtTransferRecord r in _all.Where(r => IsOwedGift(r) && r.Payload != null && r.Offered == false && !r.ToSender && now - r.Updated > KeepOwed.Ticks))
            {
                ServerLog.Info($"Transfers: {r.To} has not come for {r.Kind} {r.Id} in {KeepOwed.TotalDays:0} days; it goes back to {r.From}.");
                r.To = r.From; r.ToSender = true; r.State = Undelivered; r.Updated = now;
            }
            // Market money and listings stay until they are settled, anything open while it has a copy: dropping either loses it.
            foreach (RwtTransferRecord r in _all.Where(r => !Closed(r) && !IsMarket(r) && r.Payload == null && r.Offer == null && now - r.Updated > KeepOwed.Ticks))
                ServerLog.Warn($"Transfers: dropped {r.Kind} {r.Id} from {r.From} to {r.To}, still {r.State} after {KeepOwed.TotalDays:0} days.");
            _all.RemoveAll(r => (Closed(r) && now - r.Updated > KeepClosed.Ticks)
                                || (!Closed(r) && !IsMarket(r) && r.Payload == null && r.Offer == null && now - r.Updated > KeepOwed.Ticks));
            long total = StoredLocked(null);
            if (total <= StoreCap * 3 / 4) _nearCap = false;
            else if (!_nearCap)
            {
                _nearCap = true;
                ServerLog.Warn($"Transfers: stored copies take {total / (1024 * 1024)} of {StoreCap / (1024 * 1024)} MiB; new gifts are refused, things back, once it is full. `kmh inspect transfers` lists what is owed.");
            }
        }

        public static void Register()
        {
            KmhRouter.RegisterHandler(KmhProtocol.Kind.RwtTransferAck, OnAck);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.RwtTransferReady, OnReady);
        }

        private static void OnAck(ServerClient client, KmhEnvelope env) => OnAck(client, env, KmhRouter.OnRwtConnection);

        // Identity is the session's; the client names the delivery by the id it was announced with, and what it did with it.
        internal static void OnAck(ServerClient client, KmhEnvelope env, bool onRwtConnection)
        {
            string user = client?.GetData<UserFile>()?.Username;
            string id = env?.GetString("i") ?? "", hash = env?.GetString("h") ?? "", outcome = env?.GetString("o") ?? "";
            if (string.IsNullOrEmpty(user)) return;
            RwtTransferRecord hit;
            string to;
            if (outcome == "traded")
            {
                hit = hash.Length == 32 ? Take(r => r.State == Settling && r.SettleTo == user && r.SettleHash == hash).LastOrDefault() : null;
                to = hit?.SettleFinal ?? Completed;
            }
            else
            {
                to = outcome == "placed" ? Placed : outcome == "returned" ? Returned : outcome == "held" ? Held : null;
                // Without an id only a delivery that was never announced, so any copy with those contents is the one.
                hit = to == null ? null : id.Length > 0 ? Take(r => IsOwedGift(r) && r.To == user && r.Id == id).LastOrDefault()
                    : hash.Length == 32 ? Take(r => IsOwedGift(r) && r.To == user && r.Hash == hash).LastOrDefault() : null;
            }
            if (hit == null) return;
            if (to == Held) { Move(r => r.Id == hit.Id && IsOwedGift(r), Held, false); return; }
            // The Colony Nexus link is not ordered with the save upload, so only RWT's own connection settles: there the save holding
            // the outcome was handled first, and the copy goes only if that upload, this session's latest, landed after it was sent.
            if (!onRwtConnection) return;
            if (SavedAt(client) > hit.SentAt) Close(hit.Id, hit.State, to, null, null);
            else Pend(hit.Id, hit.State, to, Patch_ServerNetwork_SkipUnloggedPeers.SessionId(client));
        }

        // An upload began: until it lands, this session's latest save is not on disk.
        internal static void UploadStarted(ServerClient session)
        {
            if (session == null) return;
            lock (_savedAt) { _savedAt.Remove(session); _savedAt.Add(session, new System.Runtime.CompilerServices.StrongBox<long>(0)); }
        }

        // When this session's latest upload landed; 0 when it has none or the latest did not land.
        internal static long SavedAt(ServerClient session)
        {
            if (session == null) return 0;
            lock (_savedAt) return _savedAt.TryGetValue(session, out System.Runtime.CompilerServices.StrongBox<long> t) ? t.Value : 0;
        }

        private static void Pend(string id, string state, string to, int session)
        {
            lock (_lock)
            {
                RwtTransferRecord hit = _all.LastOrDefault(r => r.Id == id && r.State == state && !Closed(r));
                if (hit == null) return;
                hit.AckAs = to;
                hit.AckSession = session;
            }
            SaveToDisk();
        }

        // A save landed: it holds whatever this session confirmed before it, so those copies go.
        internal static int OnSaved(string user, ServerClient session)
        {
            if (string.IsNullOrEmpty(user) || session == null) return 0;
            long now = Now;
            lock (_savedAt) { _savedAt.Remove(session); _savedAt.Add(session, new System.Runtime.CompilerServices.StrongBox<long>(now)); }
            int sid = Patch_ServerNetwork_SkipUnloggedPeers.SessionId(session), n = 0;
            foreach (RwtTransferRecord r in Take(x => x.AckAs != null && x.AckSession == sid && (x.State == Settling ? x.SettleTo : x.To) == user && x.SentAt < now))
                if (Close(r.Id, r.State, r.AckAs, null, null) != null) n++;
            return n;
        }

        // The session ended before a save backed its confirmations: the next load is asked about each again.
        internal static int DropAcks(string user, int session)
        {
            int n = 0;
            lock (_lock)
                foreach (RwtTransferRecord r in _all.Where(r => r.AckAs != null && r.AckSession == session && (r.State == Settling ? r.SettleTo : r.To) == user && !Closed(r)))
                { r.AckAs = null; n++; }
            if (n > 0) SaveToDisk();
            return n;
        }

        internal static void Announce(ServerClient client, RwtTransferRecord r)
        {
            if (client != null && r != null) KmhRouter.SendTo(client, KmhProtocol.Kind.RwtTransferAnnounce, new { i = r.Id, h = r.Hash });
        }

        // A loaded game hears of every gift owed to it, each sent only once the game says that id is not in its save.
        private static void OnReady(ServerClient client, KmhEnvelope env)
        {
#if RWT_RT
            string user = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(user) || !KmhHandshakeHandler.ClientDeclares(client, KmhClientCapabilities.RwtTransfers)) return;
            int session = Patch_ServerNetwork_SkipUnloggedPeers.SessionId(client);
            string id = env?.GetString("i") ?? "";
            if (id.Length == 0)
            {
                // Sent to an earlier session that this one replaced before it ended: nothing says that game got it.
                foreach (RwtTransferRecord r in Take(x => IsOwedGift(x) && x.To == user && x.State == Relayed && x.SentSession != session && x.Payload != null))
                    Move(x => x.Id == r.Id && x.State == Relayed, Undelivered, false);
                foreach (RwtTransferRecord r in Take(x => IsOwedGift(x) && x.To == user && x.Payload != null)) Announce(client, r);
                return;
            }
            // Claimed before it goes, so a second answer, or a month-old return to its sender, cannot cross it.
            RwtTransferRecord g = Patch_PM_Transfers_Journal.Applied
                ? Move(x => x.Id == id && x.To == user && x.State == Undelivered && x.Payload != null, Relayed, false, x => { x.Tries++; x.SentSession = session; }) : null;
            if (g == null)
            {
                if (Count(x => x.Id == id && x.To == user && x.State == Relayed && x.SentSession == session) == 0)
                    KmhRouter.SendTo(client, KmhProtocol.Kind.RwtTransferAnnounce, new { i = id, n = true });
                return;
            }
            if (!Patch_PM_Transfers_Journal.Redeliver(client, g)) { Move(x => x.Id == g.Id && x.State == Relayed, Undelivered, false); return; }
            if (g.Tries > 1) ServerLog.Info($"Transfers: offered {user} again a {g.Kind} from {g.From} they never confirmed ({g.Things} stack(s), {g.Pawns} pawn(s)).");
#endif
        }
    }
}
