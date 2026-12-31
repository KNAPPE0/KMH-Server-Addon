#if RWT_RT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Features.Transfers;
using J = KMHServerAddon.Features.Transfers.KmhRwtTransfers;

namespace KMHServerAddon.SubProtocol.Patches
{
    // RWT's own routing, with four changes: a missing or departed partner gets the sender a Recover instead of a kick or an
    // exception that drops the asker; the trade cooldown applies to new requests only, never to answers; nothing is sent to a
    // dying session; every step is written to the journal.
    [HarmonyPatch]
    internal static class Patch_PM_Transfers_Journal
    {
        internal static Type Manager => typeof(PM_Login).Assembly.GetType(typeof(PM_Login).Namespace + ".PM_Transfers");
        private static Type _packet;
        private static PropertyInfo _step, _mode, _to, _from, _things, _pawns;
        private static MethodInfo _decode, _connected;
        private static bool _decodeTakesFlag;
        private static object _header;
        [ThreadStatic] private static byte[] _requestBytes;
        internal static bool Applied;
        internal static Action<ServerClient, int> SentForTest;

        internal static byte[] PacketBytesForTest(int mode, int step, List<string> things)
        {
            object p = Activator.CreateInstance(_packet);
            _step.SetValue(p, Enum.ToObject(_step.PropertyType, step));
            _mode.SetValue(p, Enum.ToObject(_mode.PropertyType, mode));
            _things.SetValue(p, things);
            _pawns.SetValue(p, new List<string>());
            return Encode(p);
        }

        private static bool Prepare()
        {
            if (Manager == null || AccessTools.Method(Manager, "TransferThings") == null) return false;
            _packet = AccessTools.TypeByName("RTNetwork.Packets.PKT_Transfer");
            if (_packet == null) return false;
            _step = AccessTools.Property(_packet, "CurrentStepMode");
            _mode = AccessTools.Property(_packet, "CurrentTransferMode");
            _to = AccessTools.Property(_packet, "ToTile");
            _from = AccessTools.Property(_packet, "FromTile");
            _things = AccessTools.Property(_packet, "Things");
            _pawns = AccessTools.Property(_packet, "Pawns");
            MethodInfo generic = AccessTools.GetDeclaredMethods(AccessTools.TypeByName("RTShared.Misc.Serializer") ?? typeof(object))
                                            .FirstOrDefault(m => m.Name == "ConvertBytesToObject" && m.IsGenericMethodDefinition);
            _decode = generic?.MakeGenericMethod(_packet);
            _decodeTakesFlag = _decode?.GetParameters().Length == 2;
            _connected = Features.Simulation.SimulatedColonyGate.ConnectedTarget();
            try { _header = Enum.Parse(typeof(PacketHeader), "Transfer"); } catch (Exception) { _header = null; }
            Applied = _step != null && _mode != null && _to != null && _from != null && _things != null && _pawns != null && _decode != null && _header != null;
            return Applied;
        }

        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.GetDeclaredMethods(Manager).First(m => m.Name == "Receive" && m.GetParameters().Length == 3 && m.GetParameters()[1].ParameterType == typeof(byte[]));
            yield return AccessTools.Method(Manager, "TransferThings");
        }

        [HarmonyPrefix]
        private static bool Prefix(MethodBase __originalMethod, object[] __args)
        {
            try
            {
                ServerClient client = __args[0] as ServerClient;
                if (__originalMethod.Name == "TransferThings")
                {
                    byte[] raw = _requestBytes;
                    _requestBytes = null;
                    Relay(client, __args[1], raw);
                    return false;
                }
                byte[] bytes = __args[1] as byte[];
                object p = Decode(bytes);
                if (p == null) return true;
                if (Step(p) == J.Request) { _requestBytes = bytes; return true; }
                Answer(client, p, bytes);
                return false;
            }
            catch (Exception ex)
            {
                ServerLog.Warn($"Transfers: handling a RimWorld Together transfer step threw ({ex.GetType().Name}: {ex.Message}) - the step was dropped, the player stays connected.");
                return false;
            }
        }

        internal static object Decode(byte[] bytes)
        {
            if (bytes == null) return null;
            try { return _decode.Invoke(null, _decodeTakesFlag ? new object[] { bytes, true } : new object[] { bytes }); }
            catch (Exception) { return null; }
        }

        internal static int Step(object p) => Convert.ToInt32(_step.GetValue(p));
        internal static int Mode(object p) => Convert.ToInt32(_mode.GetValue(p));
        private static int ToTile(object p) => Convert.ToInt32(_to.GetValue(p));
        private static int FromTile(object p) => Convert.ToInt32(_from.GetValue(p));
        private static List<string> Things(object p) => _things.GetValue(p) as List<string> ?? new List<string>();
        private static List<string> Pawns(object p) => _pawns.GetValue(p) as List<string> ?? new List<string>();
        internal static string Hash(object p) => J.ManifestHash(Things(p), Pawns(p));
        private static string User(ServerClient c) => c?.GetData<UserFile>()?.Username;
        private static string OwnerOf(int tile) => Patch_PM_Settlements_OwnReAdd.OwnerOf(tile);

        private static void Send(ServerClient to, object p, int step, int? mode = null)
        {
            _step.SetValue(p, Enum.ToObject(_step.PropertyType, step));
            if (mode != null) _mode.SetValue(p, Enum.ToObject(_mode.PropertyType, mode.Value));
            if (SentForTest != null) { SentForTest(to, step); return; }
            to.Listener.EnqueuePacket((PacketHeader)_header, p);
        }

        // The newest live session of that player; RWT's own check first, so a simulated colony still reads as offline.
        internal static ServerClient Live(string user, ServerClient except = null)
        {
            if (string.IsNullOrEmpty(user)) return null;
            if (except == null && _connected != null && !(_connected.Invoke(null, new object[] { user }) is true)) return null;
            return Network.ServerClients.Keys.Where(c => c != except && User(c) == user && !Patch_ServerNetwork_SkipUnloggedPeers.Leaving(c))
                                             .OrderByDescending(Patch_ServerNetwork_SkipUnloggedPeers.SessionId).FirstOrDefault();
        }

        internal static bool TradesOn => Features.FeaturesConfig.Current?.RwtDirectTrades == true;
        internal const string TradesPaused = "Direct trades are off on this server. Your things are back. Gifts and both markets still work.";
        internal const string TradeNeedsUpdate = "Trading on this server needs the newest Colony Nexus on your side. Your things are back.";
        internal const string JournalFull = "This server is holding too many transfers right now. Your things are back; try again later.";

        private static void Relay(ServerClient a, object p, byte[] raw)
        {
            string from = User(a), owner = OwnerOf(ToTile(p));
            int mode = Mode(p);
            bool gift = mode == J.Gift || mode == J.Pod;
            ServerClient b = owner == null || owner == from ? null : Live(owner);
            string refused = b == null ? null : !gift && !TradesOn ? TradesPaused : !gift && !Settles(a) ? TradeNeedsUpdate : !J.HasRoomFor(from, raw?.Length ?? 0) ? JournalFull : null;
            if (b == null || refused != null)
            {
                Send(a, p, J.Recover);
                if (owner == null) JoinDiagnostics.Record(a?.IP, from, "kept connected: sent a transfer to a tile with no colony", $"tile {ToTile(p)}");
                if (refused == null) return;
                KmhRouter.Notify(a, "negative", refused);
                ServerLog.Info($"Transfers: refused {from}'s {(gift ? "gift" : "trade")} to {owner}: {(refused == TradesPaused ? "direct trades are off" : refused == JournalFull ? "the journal is full" : "their client is too old to trade")}; their things went back.");
                return;
            }
            bool hold = HoldsForSave(mode, a), announce = gift && !hold && Announces(b);
            RwtTransferRecord rec = J.Open(mode == J.Pod ? "pod" : gift ? "gift" : "trade", from, owner, Hash(p), Things(p).Count, Pawns(p).Count, raw,
                                           !gift ? J.Asked : hold ? J.AwaitingSave : announce ? J.Undelivered : J.Relayed,
                                           hold ? Patch_ServerNetwork_SkipUnloggedPeers.SessionId(a) : 0, hold || !gift ? SavePath(a) : null, onlyIfSaved: true);
            // Not on disk, nothing would answer for these things after a crash.
            if (rec == null)
            {
                Send(a, p, J.Recover);
                KmhRouter.Notify(a, "negative", JournalFull);
                ServerLog.Warn($"Transfers: refused {from}'s {(gift ? "gift" : "trade")} to {owner}: the journal could not be written; their things went back.");
                return;
            }
            if (gift) Send(a, p, J.Accept);
            if (hold) { _ = WarnUnsaved(a, rec.Id); return; }
            if (announce) { J.Announce(b, rec); return; }
            Send(b, p, J.Request);
        }

        // Only a client that saves after sending can be held to that save; RWT's own client never says it will.
        // Without the save hook nothing releases a hold, so every gift would be called off.
        internal static bool HoldsForSave(int mode, ServerClient a) => (mode == J.Gift || mode == J.Pod) && SaveKey.Length > 0 && Announces(a);

        // A current client hears a gift's id first and asks for it only when its save lacks it; anything else is sent at once.
        internal static bool Announces(ServerClient c) => KmhHandshakeHandler.ClientDeclares(c, KmhClientCapabilities.RwtTransfers);

        internal static bool Settles(ServerClient c) => KmhHandshakeHandler.ClientDeclares(c, KmhClientCapabilities.TradeDelivery);

        private static bool Deliver(ServerClient to, string id, string from, object p, Action<RwtTransferRecord> also = null)
        {
            if (Announces(to))
            {
                RwtTransferRecord u = J.Move(x => x.Id == id && x.State == from, J.Undelivered, false, also);
                J.Announce(to, u);
                return u != null;
            }
            if (J.Move(x => x.Id == id && x.State == from, J.Relayed, false, also) == null) return false;
            Send(to, p, J.Request);
            return true;
        }

        // Where RWT's PM_Saves writes this player's save.
        internal static string SavePath(ServerClient a)
        {
            UserFile u = a?.GetData<UserFile>();
            string key = SaveKey == "get_Hash" ? u?.Hash : SaveKey == "get_Username" ? u?.Username : null;
            try { return string.IsNullOrEmpty(key) || string.IsNullOrEmpty(Master.SavesPath) ? null : System.IO.Path.Combine(Master.SavesPath, key + Maintenance.KmhSplitSaves.Ext); }
            catch (Exception) { return null; }
        }

        // RWT names saves by hash from 26.11.21.1 and by username before; the first player getter in its own write says which.
        internal static string SaveKey => _saveKey ??= FirstPlayerKey(Maintenance.Patch_PM_Saves_ReceiveSave.Target()) ?? "";
        internal static string _saveKey;

        internal static string FirstPlayerKey(MethodBase m)
        {
            try
            {
                if (m != null)
                    foreach (KeyValuePair<System.Reflection.Emit.OpCode, object> ci in PatchProcessor.ReadMethodBody(m))
                        if (ci.Value is MethodInfo g && (g.Name == "get_Hash" || g.Name == "get_Username") && g.DeclaringType == typeof(UserFile)) return g.Name;
            }
            catch (Exception) { }
            return null;
        }

        // A sender's save written after the send no longer has the things: from then on a crash on either side loses or doubles nothing.
        internal static readonly TimeSpan SaveWait = TimeSpan.FromMinutes(2);

        internal static void OnSenderSaved(ServerClient a)
        {
            string from = User(a);
            if (!Applied || string.IsNullOrEmpty(from)) return;
            int session = Patch_ServerNetwork_SkipUnloggedPeers.SessionId(a);
            foreach (RwtTransferRecord r in J.Take(x => x.State == J.AwaitingSave && !J.IsMarket(x) && x.From == from && x.Session == session))
                Release(a, r);
        }

        private static async System.Threading.Tasks.Task WarnUnsaved(ServerClient a, string id)
        {
            await System.Threading.Tasks.Task.Delay(SaveWait).ConfigureAwait(false);
            StillUnsaved(a, id);
        }

        // Never delivered unsaved: a sender who then quits reloads a save that still has the things.
        internal static void StillUnsaved(ServerClient a, string id)
        {
            RwtTransferRecord r = J.Take(x => x.Id == id && x.State == J.AwaitingSave).FirstOrDefault();
            if (r == null || Patch_ServerNetwork_SkipUnloggedPeers.Leaving(a) || !Network.ServerClients.ContainsKey(a)) return;
            ServerLog.Warn($"Transfers: {r.From} sent a {r.Kind} to {r.To} and no save came within {SaveWait.TotalSeconds:0} s - it waits for one; if {r.From} leaves first it is not delivered.");
        }

        private static void Release(ServerClient a, RwtTransferRecord r)
        {
            object p = r.Payload == null ? null : Decode(Convert.FromBase64String(r.Payload));
            if (p == null) { J.Move(x => x.Id == r.Id, J.Abandoned, true); return; }
            ServerClient b = Live(r.To);
            if (b != null) { Deliver(b, r.Id, J.AwaitingSave, p); return; }
            // The receiver left while the sender saved; the sender's client places a gift it sent as one that came back.
            if (!Deliver(a, r.Id, J.AwaitingSave, p, x => { x.To = x.From; x.ToSender = true; })) return;
            ServerLog.Info($"Transfers: {r.To} left before {r.From}'s {r.Kind} could be delivered; it went back to {r.From}.");
        }

        private static void Answer(ServerClient c, object p, byte[] raw)
        {
            string me = User(c), hash = Hash(p);
            switch (Step(p))
            {
                case J.Reject:
                {
                    string sender = OwnerOf(FromTile(p));
                    // A trade already closed (its sender left) is not reopened by a late answer.
                    RwtTransferRecord r = J.Take(x => x.Kind == "trade" && x.State == J.Asked && x.From == sender && x.To == me && x.Hash == hash).LastOrDefault();
                    if (r != null) Answered(r, J.Asked, sender, p, J.Reject, J.Rejected, true, r.Payload, r.SenderSave, r.Created);
                    break;
                }
                case J.ReRequest:
                {
                    string sender = OwnerOf(ToTile(p));
                    ServerClient a = Live(sender);
                    byte[] counter = raw;
                    RwtTransferRecord r = J.Take(x => x.Kind == "trade" && x.State == J.Asked && x.From == sender && x.To == me).LastOrDefault();
                    if (a != null && r != null && J.Move(x => x.Id == r.Id && x.State == J.Asked, J.Countered, false,
                            x => { x.CounterHash = hash; x.Offer = x.Payload; x.Payload = Convert.ToBase64String(counter); x.CounterAt = DateTime.UtcNow.Ticks; x.CounterSave = SavePath(c); }) != null)
                    {
                        Send(a, p, J.ReRequest, J.Rebound);
                        break;
                    }
                    // Nobody can answer the counter, so it goes back; an offerer already gone is owed their offer.
                    Send(c, p, J.ReReject);
                    if (r == null || a != null) break;
                    var owed = new List<RwtTransferRecord>();
                    var force = new List<string>();
                    OweBack(sender, r.Payload, r.SenderSave, r.Created, owed, force);
                    J.Close(r.Id, J.Asked, J.Abandoned, owed, force);
                    break;
                }
                case J.ReAccept:
                case J.ReReject:
                {
                    bool accept = Step(p) == J.ReAccept;
                    string receiver = OwnerOf(FromTile(p));
                    // Only an answer that claims the open counter-offer is forwarded; a duplicate or late one changes nothing.
                    RwtTransferRecord r = J.Take(x => x.Kind == "trade" && x.State == J.Countered && x.From == me && x.To == receiver && x.CounterHash == hash).LastOrDefault();
                    if (r == null) break;
                    // Accepted, the counter-offerer is owed the offer; declined, their own counter.
                    // The accepter's half is handed over by the same claim: called off a moment earlier, neither side got anything.
                    if (accept)
                    {
                        var owed = new List<RwtTransferRecord>();
                        RwtTransferRecord half = Settles(c) ? OwedTo(me, r.Payload, home: false) : null;
                        if (half != null) owed.Add(half);
                        Answered(r, J.Countered, receiver, p, J.ReAccept, J.Completed, false, r.Offer, null, 0, owed);
                        if (half?.Id != null) J.Announce(c, half);
                    }
                    else Answered(r, J.Countered, receiver, p, J.ReReject, J.Rejected, true, r.Payload, r.CounterSave, r.CounterAt);
                    break;
                }
            }
        }

        // Claimed first, sent second. The things stay owed to the waiting player until their game confirms the answer after a save;
        // one already gone is owed them at once. Returns owed by the same step are written with the claim.
        private static void Answered(RwtTransferRecord r, string fromState, string waiting, object p, int step, string final, bool own, string leg, string save, long since,
                                     List<RwtTransferRecord> owed = null, List<string> force = null)
        {
            owed ??= new List<RwtTransferRecord>();
            force ??= new List<string>();
            ServerClient w = Live(waiting);
            if (w == null || p == null)
            {
                if (own) OweBack(waiting, leg, save, since, owed, force); else OweGift(waiting, leg, owed, force);
                if (J.Close(r.Id, fromState, J.Abandoned, owed, force) != null)
                    ServerLog.Info($"Transfers: {waiting} was gone when their trade was answered; what it owed them waits for their next load.");
                return;
            }
            // A game that cannot confirm the answer would be owed it again when it leaves; RWT's own delivery is all it has.
            if (!Announces(w))
            {
                if (J.Close(r.Id, fromState, final, owed, force) != null) Send(w, p, step);
                return;
            }
            string h = Hash(p);
            int session = Patch_ServerNetwork_SkipUnloggedPeers.SessionId(w);
            if (J.Close(r.Id, fromState, J.Settling, owed, force, x =>
                {
                    x.Payload = leg; x.Offer = null; x.SettleTo = waiting; x.SettleSession = session; x.SettleFinal = final;
                    x.SettleHash = h; x.SettleOwn = own; x.SettleSave = save; x.SettleSince = since;
                }) == null) return;
            Send(w, p, step);
        }

        // The side still waiting gets RWT's own answer for "the other player said no", built from the journal's copy.
        internal static void OnSessionEnd(ServerClient client)
        {
            string user = User(client);
            if (!Applied || string.IsNullOrEmpty(user)) return;
            int session = Patch_ServerNetwork_SkipUnloggedPeers.SessionId(client);
            J.DropAcks(user, session);
            foreach (RwtTransferRecord r in J.Take(x => x.State == J.AwaitingSave && !J.IsMarket(x) && x.From == user && x.Session == session))
                CloseHold(r, user, "left");
            // An answer this session never confirmed after a save is owed, whatever its game did with it.
            foreach (RwtTransferRecord r in J.Take(x => x.State == J.Settling && x.SettleTo == user && x.SettleSession == session))
            {
                var owed = new List<RwtTransferRecord>();
                var force = new List<string>();
                Unsettled(r, owed, force);
                if (J.Close(r.Id, J.Settling, r.SettleFinal ?? J.Abandoned, owed, force) != null)
                    ServerLog.Info($"Transfers: {user} left before confirming a trade answer after a save; it waits for their next load, which is the server's copy.");
            }
            if (Live(user, client) != null) return;
            bool redeliverable = KmhHandshakeHandler.ClientDeclares(client, KmhClientCapabilities.RwtTransfers);
            foreach (RwtTransferRecord r in J.Take(x => J.IsOwedGift(x) && x.To == user && x.State == J.Relayed))
                J.Move(x => x.Id == r.Id, redeliverable ? J.Undelivered : J.Unconfirmed, !redeliverable);
            foreach (RwtTransferRecord r in J.Take(x => x.Kind == "trade" && x.State == J.Asked && x.To == user && x.Payload != null))
                Answered(r, J.Asked, r.From, Decode(Convert.FromBase64String(r.Payload)), J.Reject, J.BackToSender, true, r.Payload, r.SenderSave, r.Created);
            foreach (RwtTransferRecord r in J.Take(x => x.Kind == "trade" && x.State == J.Countered && x.From == user && x.Payload != null))
            {
                var owed = new List<RwtTransferRecord>();
                var force = new List<string>();
                OweBack(user, r.Offer, r.SenderSave, r.Created, owed, force);
                Answered(r, J.Countered, r.To, Decode(Convert.FromBase64String(r.Payload)), J.ReReject, J.BackToReceiver, true, r.Payload, r.CounterSave, r.CounterAt, owed, force);
            }
            // Otherwise the sender's later accept would give away their offer to nobody.
            foreach (RwtTransferRecord r in J.Take(x => x.Kind == "trade" && x.State == J.Countered && x.To == user && x.Offer != null))
            {
                var owed = new List<RwtTransferRecord>();
                var force = new List<string>();
                OweBack(user, r.Payload, r.CounterSave, r.CounterAt, owed, force);
                Answered(r, J.Countered, r.From, Decode(Convert.FromBase64String(r.Offer)), J.Reject, J.BackToSender, true, r.Offer, r.SenderSave, r.Created, owed, force);
            }
            foreach (RwtTransferRecord r in J.Take(x => x.Kind == "trade" && x.State == J.Asked && x.From == user && x.Payload != null))
            {
                var owed = new List<RwtTransferRecord>();
                var force = new List<string>();
                OweBack(user, r.Payload, r.SenderSave, r.Created, owed, force);
                J.Close(r.Id, J.Asked, J.Abandoned, owed, force);
            }
        }

        internal static bool CanReturn => Applied;

        // Unconfirmed: a player's own things are owed back like any give they lost track of, things meant for them as a gift.
        internal static void Unsettled(RwtTransferRecord r, List<RwtTransferRecord> owed, List<string> force)
        {
            if (r.SettleOwn) OweBack(r.SettleTo, r.Payload, r.SettleSave, r.SettleSince, owed, force);
            else OweGift(r.SettleTo, r.Payload, owed, force);
        }

        // Things a player had out in a trade nobody can finish: their next load is the server's copy, and a copy written after the
        // things left is owed them back.
        internal static void OweBack(string owner, string payload, string save, long since, List<RwtTransferRecord> owed, List<string> force)
        {
            if (string.IsNullOrEmpty(owner) || payload == null) return;
            force.Add(owner);
            if (!J.SavedSince(save, since)) return;
            RwtTransferRecord g = OwedTo(owner, payload, home: true);
            if (g == null) return;
            owed.Add(g);
            ServerLog.Info($"Transfers: {owner} had things out in a trade after their last save; they are owed back on their next load.");
        }

        // Things a trade gave a player whose game never confirmed them: owed as a gift, onto the server's copy, which cannot hold them yet.
        internal static void OweGift(string owner, string payload, List<RwtTransferRecord> owed, List<string> force)
        {
            if (string.IsNullOrEmpty(owner) || payload == null) return;
            force.Add(owner);
            RwtTransferRecord g = OwedTo(owner, payload, home: false);
            if (g != null) owed.Add(g);
        }

        private static RwtTransferRecord OwedTo(string owner, string payload, bool home)
        {
            object p = Decode(Convert.FromBase64String(payload));
            if (p == null) { ServerLog.Warn($"Transfers: a stored trade copy owed to {owner} could not be read; it is lost."); return null; }
            if (home) _to.SetValue(p, Convert.ChangeType(FromTile(p), _to.PropertyType));
            _mode.SetValue(p, Enum.ToObject(_mode.PropertyType, J.Gift));
            _step.SetValue(p, Enum.ToObject(_step.PropertyType, J.Request));
            byte[] bytes = Encode(p);
            if (bytes == null) return null;
            // Owed by the server to the player, so a month away never sends it to anyone else.
            return new RwtTransferRecord { Kind = "gift", From = owner, To = owner, Hash = Hash(p), Things = Things(p).Count, Pawns = Pawns(p).Count,
                                           Payload = Convert.ToBase64String(bytes), State = J.Undelivered, ToSender = true, Offered = false };
        }

        internal static byte[] Encode(object p)
        {
            try
            {
                MethodInfo bytes = AccessTools.GetDeclaredMethods(AccessTools.TypeByName("RTShared.Misc.Serializer")).First(m => m.Name == "ConvertObjectToBytes");
                object[] args = bytes.GetParameters().Length == 2 ? new object[] { p, true } : new object[] { p };
                return (byte[])(bytes.IsGenericMethodDefinition ? bytes.MakeGenericMethod(_packet) : bytes).Invoke(null, args);
            }
            catch (Exception ex) { ServerLog.Warn($"Transfers: could not store a returned trade ({ex.GetType().Name}); it stays in the save copy only."); return null; }
        }

        // A save written since the hold no longer has the things, so the gift goes on; otherwise the sender keeps them, and loads that copy.
        private static void CloseHold(RwtTransferRecord r, string user, string why)
        {
            if (J.SavedSinceHold(r))
            {
                object p = r.Payload == null ? null : Decode(Convert.FromBase64String(r.Payload));
                ServerClient b = Live(r.To);
                if (p == null) { J.Move(x => x.Id == r.Id, J.Abandoned, true); return; }
                if (b == null) J.Move(x => x.Id == r.Id && x.State == J.AwaitingSave, J.Undelivered, false);
                else Deliver(b, r.Id, J.AwaitingSave, p);
                ServerLog.Info($"Transfers: {user} {why} right after the save that sent a {r.Kind} to {r.To}; it goes ahead.");
            }
            else if (J.Move(x => x.Id == r.Id && x.State == J.AwaitingSave, J.SenderUnsaved, true) != null)
            {
                J.MarkServerCopy(user);
                ServerLog.Info($"Transfers: {user} {why} before saving after sending a {r.Kind} to {r.To}; it was not delivered, and {user}'s next load is the server's copy, which still has those things.");
            }
        }

        // Before a player's save goes out: holds from their earlier sessions are decided by the copy about to be sent.
        internal static void CloseHoldsBeforeLoad(ServerClient client)
        {
            string user = User(client);
            if (!Applied || string.IsNullOrEmpty(user)) return;
            int session = Patch_ServerNetwork_SkipUnloggedPeers.SessionId(client);
            foreach (RwtTransferRecord r in J.Take(x => x.State == J.AwaitingSave && !J.IsMarket(x) && x.From == user && (x.Session != session || x.Created < J.Boot)))
                CloseHold(r, user, "came back");
        }

        internal static bool Redeliver(ServerClient client, RwtTransferRecord r)
        {
            if (!Applied || r?.Payload == null) return false;
            object p = Decode(Convert.FromBase64String(r.Payload));
            if (p == null || Hash(p) != r.Hash) return false;
            Send(client, p, J.Request);
            return true;
        }
    }
}
#endif
