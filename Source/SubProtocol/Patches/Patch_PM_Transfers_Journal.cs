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
            MethodInfo bytes = AccessTools.GetDeclaredMethods(AccessTools.TypeByName("RTShared.Misc.Serializer")).First(m => m.Name == "ConvertObjectToBytes");
            object[] args = bytes.GetParameters().Length == 2 ? new object[] { p, true } : new object[] { p };
            return (byte[])(bytes.IsGenericMethodDefinition ? bytes.MakeGenericMethod(_packet) : bytes).Invoke(null, args);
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

        private static void Relay(ServerClient a, object p, byte[] raw)
        {
            string from = User(a), owner = OwnerOf(ToTile(p));
            int mode = Mode(p);
            ServerClient b = owner == null || owner == from ? null : Live(owner);
            if (b == null)
            {
                Send(a, p, J.Recover);
                if (owner == null) JoinDiagnostics.Record(a?.IP, from, "kept connected: sent a transfer to a tile with no colony", $"tile {ToTile(p)}");
                return;
            }
            bool gift = mode == J.Gift || mode == J.Pod;
            bool hold = HoldsForSave(mode, a);
            RwtTransferRecord rec = J.Open(mode == J.Pod ? "pod" : gift ? "gift" : "trade", from, owner, Hash(p), Things(p).Count, Pawns(p).Count, raw,
                                           !gift ? J.Asked : hold ? J.AwaitingSave : J.Relayed, hold ? Patch_ServerNetwork_SkipUnloggedPeers.SessionId(a) : 0,
                                           hold ? SavePath(a) : null);
            if (gift) Send(a, p, J.Accept);
            if (hold) { _ = ReleaseLater(a, rec.Id); return; }
            Send(b, p, J.Request);
        }

        // Only a client that saves after sending can be held to that save; RWT's own client never says it will.
        internal static bool HoldsForSave(int mode, ServerClient a)
            => (mode == J.Gift || mode == J.Pod) && KmhHandshakeHandler.ClientDeclares(a, KmhClientCapabilities.RwtTransfers);

        // Where RWT's PM_Saves writes this player's save.
        internal static string SavePath(ServerClient a)
        {
            UserFile u = a?.GetData<UserFile>();
            string key = SaveKey == "get_Hash" ? u?.Hash : SaveKey == "get_Username" ? u?.Username : null;
            try { return string.IsNullOrEmpty(key) || string.IsNullOrEmpty(Master.SavesPath) ? null : System.IO.Path.Combine(Master.SavesPath, key + RwtPackets.Ext); }
            catch (Exception) { return null; }
        }

        // RWT names saves by hash from 26.11.21.1 and by username before; the first player getter in its own write says which.
        internal static string SaveKey => _saveKey ??= FirstPlayerKey(Maintenance.Patch_PM_Saves_ReceiveSave.Target()) ?? "";
        private static string _saveKey;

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

        private static async System.Threading.Tasks.Task ReleaseLater(ServerClient a, string id)
        {
            await System.Threading.Tasks.Task.Delay(SaveWait).ConfigureAwait(false);
            RwtTransferRecord r = J.Take(x => x.Id == id && x.State == J.AwaitingSave).FirstOrDefault();
            if (r == null || Patch_ServerNetwork_SkipUnloggedPeers.Leaving(a) || !Network.ServerClients.ContainsKey(a)) return;
            ServerLog.Warn($"Transfers: {r.From} sent a {r.Kind} to {r.To} and no save came within {SaveWait.TotalSeconds:0} s - delivering it anyway.");
            Release(a, r);
        }

        private static void Release(ServerClient a, RwtTransferRecord r)
        {
            object p = r.Payload == null ? null : Decode(Convert.FromBase64String(r.Payload));
            if (p == null) { J.Move(x => x.Id == r.Id, J.Abandoned, true); return; }
            ServerClient b = Live(r.To);
            if (b != null)
            {
                if (J.Move(x => x.Id == r.Id && x.State == J.AwaitingSave, J.Relayed, false) != null) Send(b, p, J.Request);
                return;
            }
            // The receiver left while the sender saved; the sender's client places a gift it sent as one that came back.
            if (J.Move(x => x.Id == r.Id && x.State == J.AwaitingSave, J.Relayed, false, x => { x.To = x.From; x.ToSender = true; }) == null) return;
            Send(a, p, J.Request);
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
                    ServerClient a = Live(sender);
                    J.Move(r => r.Kind == "trade" && r.State == J.Asked && r.From == sender && r.To == me && r.Hash == hash, a == null ? J.Abandoned : J.Rejected, true);
                    if (a != null) Send(a, p, J.Reject);
                    break;
                }
                case J.ReRequest:
                {
                    string sender = OwnerOf(ToTile(p));
                    ServerClient a = Live(sender);
                    if (a == null) { Send(c, p, J.ReReject); J.Move(r => r.Kind == "trade" && r.State == J.Asked && r.From == sender && r.To == me, J.Abandoned, true); break; }
                    byte[] counter = raw;
                    J.Move(r => r.Kind == "trade" && r.State == J.Asked && r.From == sender && r.To == me, J.Countered, false,
                           r => { r.CounterHash = hash; r.Payload = Convert.ToBase64String(counter); });
                    Send(a, p, J.ReRequest, J.Rebound);
                    break;
                }
                case J.ReAccept:
                case J.ReReject:
                {
                    bool accept = Step(p) == J.ReAccept;
                    string receiver = OwnerOf(FromTile(p));
                    ServerClient b = Live(receiver);
                    J.Move(r => r.Kind == "trade" && r.State == J.Countered && r.From == me && r.To == receiver && r.CounterHash == hash,
                           b == null ? J.Abandoned : accept ? J.Completed : J.Rejected, true);
                    if (b != null) Send(b, p, accept ? J.ReAccept : J.ReReject);
                    break;
                }
            }
        }

        // The side still waiting gets RWT's own answer for "the other player said no", built from the journal's copy.
        internal static void OnSessionEnd(ServerClient client)
        {
            string user = User(client);
            if (!Applied || string.IsNullOrEmpty(user)) return;
            int session = Patch_ServerNetwork_SkipUnloggedPeers.SessionId(client);
            foreach (RwtTransferRecord r in J.Take(x => x.State == J.AwaitingSave && !J.IsMarket(x) && x.From == user && x.Session == session))
            {
                if (J.SavedSinceHold(r))
                {
                    object p = r.Payload == null ? null : Decode(Convert.FromBase64String(r.Payload));
                    ServerClient b = Live(r.To);
                    if (p == null) { J.Move(x => x.Id == r.Id, J.Abandoned, true); continue; }
                    if (b == null) J.Move(x => x.Id == r.Id && x.State == J.AwaitingSave, J.Undelivered, false);
                    else if (J.Move(x => x.Id == r.Id && x.State == J.AwaitingSave, J.Relayed, false) != null) Send(b, p, J.Request);
                    ServerLog.Info($"Transfers: {user} left right after the save that sent a {r.Kind} to {r.To}; it goes ahead.");
                }
                else if (J.Move(x => x.Id == r.Id && x.State == J.AwaitingSave, J.SenderUnsaved, true) != null)
                    ServerLog.Info($"Transfers: {user} left before saving after sending a {r.Kind} to {r.To}; it was not delivered, and {user}'s own save still has those things.");
            }
            if (Live(user, client) != null) return;
            bool redeliverable = KmhHandshakeHandler.ClientDeclares(client, KmhClientCapabilities.RwtTransfers);
            foreach (RwtTransferRecord r in J.Take(x => J.IsOwedGift(x) && x.To == user && x.State == J.Relayed))
                J.Move(x => x.Id == r.Id, redeliverable ? J.Undelivered : J.Unconfirmed, !redeliverable);
            foreach (RwtTransferRecord r in J.Take(x => x.Kind == "trade" && x.State == J.Asked && x.To == user && x.Payload != null))
                AnswerFor(r, r.From, J.Reject, J.BackToSender, "left before answering a trade");
            foreach (RwtTransferRecord r in J.Take(x => x.Kind == "trade" && x.State == J.Countered && x.From == user && x.Payload != null))
                AnswerFor(r, r.To, J.ReReject, J.BackToReceiver, "left before answering a counter-offer");
        }

        private static void AnswerFor(RwtTransferRecord r, string waiting, int step, string state, string why)
        {
            ServerClient w = Live(waiting);
            object p = Decode(Convert.FromBase64String(r.Payload));
            if (w == null || p == null) { J.Move(x => x.Id == r.Id, J.Abandoned, true); return; }
            if (J.Move(x => x.Id == r.Id, state, true) == null) return;
            Send(w, p, step);
            ServerLog.Info($"Transfers: {(state == J.BackToSender ? r.To : r.From)} {why}; {waiting} got their things back.");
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
