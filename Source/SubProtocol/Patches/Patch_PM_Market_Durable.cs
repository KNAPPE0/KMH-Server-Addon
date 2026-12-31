#if RWT_RT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Features.Transfers;
using Newtonsoft.Json;
using J = KMHServerAddon.Features.Transfers.KmhRwtTransfers;

namespace KMHServerAddon.SubProtocol.Patches
{
    // A market delivery is settled by the first save after the client's mark, which rides the same connection as that save.
    internal static class KmhRwtMarket
    {
        internal static bool Applied => Patch_PM_Market_Payment.Hooked && Patch_PM_Market_Buy.Hooked && Patch_PM_Market_Payout.Hooked
                                     && Patch_PM_Login_MarketPayout.Hooked;
        internal static object Gate => Patch_PM_Market_Lock.Gate;
        [ThreadStatic] internal static ServerClient Buyer;
        private static int _recovered;

        internal static bool Holds(ServerClient c) => Applied && KmhHandshakeHandler.ClientDeclares(c, KmhClientCapabilities.RwtMarket);

        private static string User(ServerClient c) => c?.GetData<UserFile>()?.Username;
        private static string HashOf(ServerClient c) => c?.GetData<UserFile>()?.Hash;
        private static int Session(ServerClient c) => Patch_ServerNetwork_SkipUnloggedPeers.SessionId(c);

        internal static int Pending(object player)
        {
            try { return Convert.ToInt32(AccessTools.Property(player?.GetType(), "PendingMarketPayment")?.GetValue(player) ?? 0); }
            catch (Exception) { return 0; }
        }

        internal static void OpenPayment(ServerClient c, int amount)
        {
            J.Open(J.MarketPay, "market", User(c), HashOf(c), 0, 0, null, J.AwaitingSave, Session(c), Patch_PM_Transfers_Journal.SavePath(c), amount);
            ServerLog.Info($"Market: {User(c)} collects {amount} silver; it stays owed until their game saves with it.");
        }

        internal static void OpenSale(ServerClient buyer, object entry)
        {
            string id = Traverse.Create(entry).Property("Identifier").GetValue() as string ?? "";
            string seller = (AccessTools.Property(entry.GetType(), "OwnerHash") ?? AccessTools.Property(entry.GetType(), "Owner"))?.GetValue(entry) as string ?? "";
            int cost = Convert.ToInt32(Traverse.Create(entry).Property("ThingCost").GetValue() ?? 0);
            byte[] json = System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(entry));
            J.Open(J.MarketSale, User(buyer), seller, id, 1, 0, json, J.AwaitingSave, Session(buyer), Patch_PM_Transfers_Journal.SavePath(buyer), cost);
            ServerLog.Info($"Market: {User(buyer)} bought listing {id}; the seller is paid once {User(buyer)}'s game saves with it.");
        }

        // Identity is the session's; the client names only which delivery it is placing.
        internal static void OnPlacing(ServerClient client, KmhEnvelope env)
        {
            string user = User(client), kind = env?.GetString("k") ?? "", id = env?.GetString("id") ?? "";
            if (string.IsNullOrEmpty(user)) return;
            int session = Session(client);
            long now = DateTime.UtcNow.Ticks;
            if (kind == "pay")
                J.Move(r => r.Kind == J.MarketPay && r.To == user && r.Session == session && r.State == J.AwaitingSave, J.Placing, false, r => r.PlacingAt = now);
            else if (kind == "buy" && id.Length > 0)
                J.Move(r => r.Kind == J.MarketSale && r.From == user && r.Session == session && r.State == J.AwaitingSave && r.Hash == id, J.Placing, false, r => r.PlacingAt = now);
        }

        private static bool Mine(RwtTransferRecord r, string user, int session)
            => r.Session == session && ((r.Kind == J.MarketPay && r.To == user) || (r.Kind == J.MarketSale && r.From == user));

        // The save came over the same connection after the mark, so it has what was placed.
        internal static void OnSaved(ServerClient client)
        {
            string user = User(client);
            if (!Applied || string.IsNullOrEmpty(user)) return;
            int session = Session(client);
            foreach (RwtTransferRecord r in J.Take(x => Mine(x, user, session) && x.State == J.Placing)) Settle(r);
        }

        internal static void OnSessionEnd(ServerClient client)
        {
            string user = User(client);
            if (!Applied || string.IsNullOrEmpty(user)) return;
            int session = Session(client);
            foreach (RwtTransferRecord r in J.Take(x => Mine(x, user, session) && (x.State == J.AwaitingSave || x.State == J.Placing)))
            {
                if (r.State == J.Placing && J.SavedSince(r, r.PlacingAt)) Settle(r);
                else Undo(r);
            }
        }

        // Sessions do not survive a restart: what a save already holds is settled, the rest goes back.
        internal static void RecoverOnce()
        {
            if (!Applied || Interlocked.Exchange(ref _recovered, 1) == 1) return;
            List<RwtTransferRecord> left = J.Take(x => (x.Kind == J.MarketPay || x.Kind == J.MarketSale) && (x.State == J.AwaitingSave || x.State == J.Placing));
            foreach (RwtTransferRecord r in left)
            {
                if (r.State == J.Placing && J.SavedSince(r, r.PlacingAt)) Settle(r);
                else Undo(r);
            }
            if (left.Count > 0) ServerLog.Info($"Market: settled {left.Count} delivery(ies) left open by the last stop.");
        }

        // Before a player's save goes out: their earlier sessions' deliveries are decided by the copy about to be sent.
        internal static void CloseBeforeLoad(ServerClient client)
        {
            string user = User(client);
            if (!Applied || string.IsNullOrEmpty(user)) return;
            int session = Session(client);
            foreach (RwtTransferRecord r in J.Take(x => ((x.Kind == J.MarketPay && x.To == user) || (x.Kind == J.MarketSale && x.From == user))
                                                       && (x.State == J.AwaitingSave || x.State == J.Placing) && (x.Session != session || x.Created < J.Boot)))
            {
                if (r.State == J.Placing && J.SavedSince(r, r.PlacingAt)) Settle(r);
                else Undo(r, payNow: false);
            }
        }

        private static void Settle(RwtTransferRecord r)
        {
            lock (Gate)
            {
                if (J.Move(x => x.Id == r.Id && x.State == r.State, J.Completed, true) == null) return;
                if (r.Kind != J.MarketSale) return;
                object entry = Entry(r);
                try { if (entry != null) Patch_PM_Market_Payout.Pay(entry); }
                catch (Exception ex) { ServerLog.Warn($"Market: paying the seller of listing {r.Hash} threw {(ex.InnerException ?? ex).GetType().Name}; the sale stands."); }
            }
        }

        // Decided by the server's copy, so the player's next load is that copy: their own may already hold the delivery.
        private static void Undo(RwtTransferRecord r, bool payNow = true)
        {
            lock (Gate)
            {
                if (r.Kind == J.MarketPay)
                {
                    if (J.Move(x => x.Id == r.Id && x.State == r.State, J.Restored, true) == null) return;
                    J.MarkServerCopy(r.To);
                    Owe(r.Hash, r.To, r.Silver, payNow);
                    ServerLog.Info($"Market: {r.To} left before their game saved the {r.Silver} silver they collected; it is owed to them again, and their next load is the server's copy.");
                    return;
                }
                if (J.Count(x => x.Id == r.Id && x.State == r.State) == 0) return;
                J.MarkServerCopy(r.From);
                object entry = Entry(r), file = AccessTools.Property(typeof(Master), "MarketFile")?.GetValue(null);
                MethodInfo add = AccessTools.Method(file?.GetType(), "AddEntry");
                if (entry == null || add == null) return;
                // Left open on failure, so the next start's recovery tries again rather than losing the listing.
                string why = null;
                try { add.Invoke(file, new[] { entry }); }
                catch (Exception ex) { why = (ex.InnerException ?? ex).GetType().Name; }
                if (why == null && !Listed(r.Hash)) why = "RWT did not list and save it";
                if (why != null)
                {
                    // A listing RWT holds only in memory is gone at the next start, which re-lists it from this record.
                    object held = Patch_PM_Market_Lock.Entries().FirstOrDefault(e => Id(e) == r.Hash);
                    if (held != null) try { AccessTools.Method(file.GetType(), "RemoveEntry")?.Invoke(file, new[] { held }); } catch (Exception) { }
                    ServerLog.Warn($"Market: listing {r.Hash} could not go back on the market ({why}); the next start tries again.");
                    return;
                }
                J.Move(x => x.Id == r.Id && x.State == r.State, J.Restored, true);
                ServerLog.Info($"Market: {r.From} left before their game saved listing {r.Hash}; it is back on the market and its seller was not paid.");
            }
        }

        private static string Id(object entry) => Traverse.Create(entry).Property("Identifier").GetValue() as string;

        // RWT 26.11 writes one file per listing in a folder, older builds the whole market to one file.
        private static bool Listed(string id)
        {
            if (!Patch_PM_Market_Lock.Entries().Any(e => Id(e) == id)) return false;
            string path = AccessTools.Property(AccessTools.TypeByName("RTShared.Files.Marketplace.FL_Market"), "SavePath")?.GetValue(null) as string;
            if (string.IsNullOrEmpty(path)) return true;
            try { return System.IO.Directory.Exists(path) ? System.IO.File.Exists(System.IO.Path.Combine(path, id + ".json")) : System.IO.File.Exists(path) && System.IO.File.ReadAllText(path).Contains(id); }
            catch (Exception) { return false; }
        }

        private static object Entry(RwtTransferRecord r)
        {
            try
            {
                Type t = Patch_PM_Market_Payout.EntryType;
                return r.Payload == null || t == null ? null : JsonConvert.DeserializeObject(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(r.Payload)), t);
            }
            catch (Exception) { return null; }
        }

        // RWT wrote an offline seller's money into their file, which a login in that moment overwrote with its own copy.
        internal static void Owe(string hash, string user, int amount, bool payNow = true)
        {
            if (string.IsNullOrEmpty(hash) || amount <= 0) return;
            lock (Gate)
            {
                J.Open(J.MarketOwed, "market", user ?? "", hash, 0, 0, null, J.Owed, silver: amount);
                ServerClient live = payNow ? LiveByHash(hash) : null;
                if (live != null) PayOwed(live);
            }
        }

        internal static void OweOffline(UserFile file, int total)
        {
            if (file == null) return;
            Owe(file.Hash, file.Username, total - Pending(file));
        }

        internal static void PayOwed(ServerClient client)
        {
            object player = client?.GetData<UserFile>();
            string hash = HashOf(client);
            if (player == null || string.IsNullOrEmpty(hash)) return;
            lock (Gate)
            {
                List<RwtTransferRecord> owed = J.Take(x => x.Kind == J.MarketOwed && x.State == J.Owed && x.Hash == hash);
                int sum = owed.Sum(x => x.Silver);
                if (sum <= 0) return;
                MethodInfo update = AccessTools.Method(player.GetType(), "UpdatePayment");
                if (update == null) return;
                update.Invoke(player, new object[] { Pending(player) + sum });
                foreach (RwtTransferRecord r in owed) J.Move(x => x.Id == r.Id && x.State == J.Owed, J.Paid, true);
                ServerLog.Info($"Market: {User(client)} has {sum} silver from market sales waiting to collect.");
            }
        }

        private static ServerClient LiveByHash(string hash)
        {
            ServerClient best = null;
            foreach (ServerClient c in Network.ServerClients.Keys)
            {
                if (c == null || Patch_ServerNetwork_SkipUnloggedPeers.Leaving(c) || HashOf(c) != hash) continue;
                if (best == null || Session(c) > Session(best)) best = c;
            }
            return best;
        }
    }

    [HarmonyPatch]
    internal static class Patch_PM_Market_Payment
    {
        internal static bool Hooked;
        private static MethodBase TargetMethod() => AccessTools.Method(Patch_PM_Market_Lock.Manager, "OnPayment");
        private static bool Prepare() => Hooked = Patch_PM_Market_Lock.Manager != null && TargetMethod() != null;

        [HarmonyPrefix]
        private static void Prefix(ServerClient __0)
        {
            try
            {
                if (!KmhRwtMarket.Holds(__0)) return;
                int amount = KmhRwtMarket.Pending(__0?.GetData<UserFile>());
                if (amount > 0) KmhRwtMarket.OpenPayment(__0, amount);
            }
            catch (Exception ex) { ServerLog.Warn($"Market: payment hold threw {ex.GetType().Name}; RWT pays as before."); }
        }
    }

    [HarmonyPatch]
    internal static class Patch_PM_Market_Buy
    {
        internal static bool Hooked;
        private static MethodBase TargetMethod() => AccessTools.Method(Patch_PM_Market_Lock.Manager, "OnBuy");
        private static bool Prepare() => Hooked = Patch_PM_Market_Lock.Manager != null && TargetMethod() != null;

        [HarmonyPrefix]
        private static void Prefix(ServerClient __0) => KmhRwtMarket.Buyer = KmhRwtMarket.Holds(__0) ? __0 : null;

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception)
        {
            KmhRwtMarket.Buyer = null;
            return __exception;
        }
    }

    [HarmonyPatch]
    internal static class Patch_PM_Market_Payout
    {
        internal static bool Hooked;
        internal static int Redirected;
        internal static MethodInfo Target() => AccessTools.Method(Patch_PM_Market_Lock.Manager, "GiveMoneyToSeller");
        internal static Type EntryType => Target()?.GetParameters().FirstOrDefault()?.ParameterType;
        private static MethodBase TargetMethod() => Target();
        private static bool Prepare() => Patch_PM_Market_Lock.Manager != null && Target() != null;

        internal static void Pay(object entry) => Target().Invoke(null, new[] { entry });

        // A sale to a client that marks its deliveries waits for the buyer's save.
        [HarmonyPrefix]
        private static bool Prefix(object __0)
        {
            ServerClient buyer = KmhRwtMarket.Buyer;
            if (buyer == null || __0 == null) return true;
            try { KmhRwtMarket.OpenSale(buyer, __0); return false; }
            catch (Exception ex) { ServerLog.Warn($"Market: sale hold threw {ex.GetType().Name}; the seller is paid now."); return true; }
        }

        private static readonly MethodInfo Owe = AccessTools.Method(typeof(KmhRwtMarket), nameof(KmhRwtMarket.OweOffline));

        // Only the offline seller's file write changes: the amount stays RWT's own.
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            bool offline = false;
            Redirected = 0;
            foreach (CodeInstruction ci in code)
            {
                if (ci.operand is MethodInfo m)
                {
                    if (m == Owe) Redirected++;
                    else if (m.Name == "GetUserFileFromHash" || m.Name == "GetUserFileFromName") offline = true;
                    else if (offline && m.Name == "UpdatePayment" && Redirected == 0) { ci.opcode = System.Reflection.Emit.OpCodes.Call; ci.operand = Owe; Redirected++; }
                }
                yield return ci;
            }
            Hooked = Redirected == 1;
        }
    }

    // RWT names a listing by its millisecond, so two added in the same millisecond share a name (on 26.11, a file too).
    [HarmonyPatch]
    internal static class Patch_PM_Market_UniqueId
    {
        internal static bool Hooked;
        internal static int Replaced;
        internal static MethodInfo Target() => AccessTools.Method(Patch_PM_Market_Lock.Manager, "OnAdd");
        private static MethodBase TargetMethod() => Target();
        private static bool Prepare() => Patch_PM_Market_Lock.Manager != null && Target() != null;

        private static readonly MethodInfo Unique = AccessTools.Method(typeof(Patch_PM_Market_UniqueId), nameof(UniqueId));
        private static readonly MethodInfo Hasher = AccessTools.Method(AccessTools.TypeByName("RTShared.Misc.Hasher"), "GetHashFromString");

        internal static string Hash(object input, bool noSpecialChars) => Hasher.Invoke(null, new[] { input, noSpecialChars }) as string;

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            List<CodeInstruction> list = code.ToList();
            Replaced = 0;
            for (int i = 0; i + 1 < list.Count; i++)
            {
                if (!(list[i].operand is MethodInfo m) || !(list[i + 1].operand is MethodInfo next) || next.Name != "set_Identifier") continue;
                if (m == Unique) Replaced++;
                else if (m == Hasher && Replaced == 0) { list[i].opcode = System.Reflection.Emit.OpCodes.Call; list[i].operand = Unique; Replaced++; }
            }
            Hooked = Replaced == 1;
            if (!Hooked) ServerLog.Warn("Market: RWT's listing names were not found; two listings made in the same millisecond can still share one.");
            return list;
        }

        // Runs under the market lock, which holds every market packet, so no other listing takes the name in between.
        internal static string UniqueId(object input, bool noSpecialChars)
        {
            string id = Hash(input, noSpecialChars);
            var taken = new HashSet<string>(Patch_PM_Market_Lock.Entries().Select(e => Traverse.Create(e).Property("Identifier").GetValue() as string).Where(x => x != null));
            for (int n = 1; taken.Contains(id); n++) id = Hash(input + "-" + n, noSpecialChars);
            return id;
        }
    }

    // RWT sends the server's copy at login but the game loads its own whenever it has one, unless told otherwise.
    [HarmonyPatch]
    internal static class Patch_PM_Saves_ServerCopy
    {
        internal static bool Hooked;
        internal static MethodInfo Target()
        {
            Type saves = typeof(PM_Login).Assembly.GetType(typeof(PM_Login).Namespace + ".PM_Saves");
            MethodInfo m = saves == null ? null : AccessTools.Method(saves, "SendSaveToClient");
            // The inserted ldarg.0 must be the player's connection, or every login would hand ForceFor something else.
            ParameterInfo[] ps = m?.GetParameters();
            return m != null && m.IsStatic && ps.Length > 0 && ps[0].ParameterType == typeof(ServerClient) ? m : null;
        }
        private static MethodBase TargetMethod() => Target();
        private static bool Prepare() => Target() != null;

        internal static readonly MethodInfo Force = AccessTools.Method(typeof(Patch_PM_Saves_ServerCopy), nameof(ForceOnce));

        // RWT's own setting stays first: ForceUseSave = its value, or this player's.
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            List<CodeInstruction> list = code.ToList();
            int done = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (!(list[i].operand is MethodInfo m) || m.Name != "set_ForceUseSave") continue;
                if (i > 0 && list[i - 1].Calls(Force)) { done++; continue; }
                if (done > 0) continue;
                list.InsertRange(i, new[] { new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_0), new CodeInstruction(System.Reflection.Emit.OpCodes.Call, Force) });
                i += 2;
                done++;
            }
            Hooked = done == 1;
            if (!Hooked) ServerLog.Warn("Saves: RWT's step that sends a player their save was not found; a player whose gift or market delivery was undone may load their own copy and keep it twice.");
            return list;
        }

        // A save sent in parts asks once per part; the first answer holds for the whole save.
        [ThreadStatic] private static ServerClient _asked;
        [ThreadStatic] private static bool _answer;
        internal static void NewLoad() => _asked = null;

        internal static bool ForceOnce(bool configured, ServerClient client)
        {
            if (client != null && ReferenceEquals(_asked, client)) return _answer;
            _answer = ForceFor(configured, client);
            _asked = client;
            return _answer;
        }

        internal static bool ForceFor(bool configured, ServerClient client)
        {
            string user = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(user)) return configured;
            try
            {
                KmhRwtMarket.CloseBeforeLoad(client);
                Patch_PM_Transfers_Journal.CloseHoldsBeforeLoad(client);
                // Kept until a save comes back from this session: a load that fails or is refused is forced again next time.
                bool mine = J.ServerCopySent(user, client);
                if (mine && !configured)
                    ServerLog.Info($"Saves: {user} loads the server's copy of their colony: a gift, trade or market delivery was decided by it. Their game keeps its own copy as a backup; putting that back would repeat the delivery.");
                return configured || mine;
            }
            catch (Exception ex)
            {
                ServerLog.Warn($"Saves: choosing which copy {user} loads threw {(ex.InnerException ?? ex).GetType().Name}; RWT's setting stands.");
                return configured;
            }
        }
    }

    [HarmonyPatch]
    internal static class Patch_PM_Login_MarketPayout
    {
        internal static bool Hooked;
        private static MethodBase TargetMethod() => AccessTools.Method(typeof(PM_Login), "PostLogin");
        private static bool Prepare() => Hooked = TargetMethod() != null;

        [HarmonyPostfix]
        private static void Postfix(ServerClient __0)
        {
            // Harmony runs this after the held PostLogin too; owed silver waits until native PostLogin runs at admission.
            if (Features.Enforcement.EnforcementAdmission.IsHeld(__0)) return;
            try
            {
                KmhRwtMarket.RecoverOnce();
                KmhRwtMarket.PayOwed(__0);
            }
            catch (Exception ex) { ServerLog.Warn($"Market: paying out owed silver threw {(ex.InnerException ?? ex).GetType().Name}; it stays owed."); }
        }
    }
}
#endif
