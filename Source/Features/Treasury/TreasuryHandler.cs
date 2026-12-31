using KMHServerAddon.Diagnostics;
using KMHServerAddon.Features.Treasury.Dto;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Features.Treasury
{
    // A deposit amount is client-asserted, so the per-transaction cap applies whatever the access mode says.
    internal static class TreasuryHandler
    {
        // Guards a just-made deposit against the reconnect that races its first save.
        private const int ReconcileGraceSeconds = 120;

        public static void Register()
        {
            KmhRouter.RegisterHandler(KmhProtocol.Kind.TreasuryOpen,             OnOpen);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.TreasuryRequest,          OnRequest);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.TreasuryDepositSilver,    (c, e) => PerUser(c, OnDepositSilver, e));
            KmhRouter.RegisterHandler(KmhProtocol.Kind.TreasuryWithdrawSilver,   OnWithdrawSilver);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.TreasuryDepositItem,      (c, e) => PerUser(c, OnDepositItem, e));
            KmhRouter.RegisterHandler(KmhProtocol.Kind.TreasuryWithdrawItem,     OnWithdrawItem);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.TreasuryDiscardItem,      OnDiscardItem);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.TreasuryDepositConfirm,   OnDepositConfirm);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.TreasuryDepositReconcile, OnDepositReconcile);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.TreasuryDepositPreflight, OnDepositPreflight);
        }

        // Owner is the exact session, not the name: a token waives the cooldown and per-deposit cap, so a reconnect can't spend it.
        private struct PreApproval
        {
            public string User, Kind, ItemDefName;
            public long   Amount;
            public int    Qty;
            public long   ExpiryTicks, LateUntilTicks;
            public ServerClient Owner;
            public bool   Parked;
        }
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, PreApproval> _preflight
            = new System.Collections.Concurrent.ConcurrentDictionary<string, PreApproval>();
        private const int PreflightTtlSeconds = 30;

        // The client takes the goods when the approval reaches it, so a long save or a slow link can land the deposit
        // after the 30 s: it still completes its own approval (same session, exact goods, once), never a broader one.
        internal static readonly TimeSpan LateWindow = TimeSpan.FromMinutes(10);
        internal const int MaxOpenApprovals = 4;

        // Approved deposits that may still commit: their goods may already have left a colony, so they land even in maintenance.
        internal static int OpenApprovals(long nowTicks)
        {
            int n = 0;
            foreach (PreApproval a in _preflight.Values) if (a.LateUntilTicks > nowTicks || a.Parked) n++;
            return n;
        }

        // An approved deposit refused at the maintenance gate would be lost, so it waits for the gate and then runs as sent.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (ServerClient Client, KmhEnvelope Env)> _parked
            = new System.Collections.Concurrent.ConcurrentDictionary<string, (ServerClient, KmhEnvelope)>(StringComparer.Ordinal);
        private static int _draining;

        // Each hold's transaction row, written before the player is told: a crash keeps it, and boot lands it as the drain would.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Transactions.KmhTransaction> _heldRows
            = new System.Collections.Concurrent.ConcurrentDictionary<string, Transactions.KmhTransaction>(StringComparer.Ordinal);
        private static readonly object _parkLock = new object();

        // A landing may run again after a crash, and only a pending deposit is idempotent by its txn id.
        [ThreadStatic] private static bool _landingHeld;

        internal static int ParkedDeposits => _parked.Count;

        internal static bool ParkIfApproved(ServerClient client, KmhEnvelope env)
        {
            if (env == null || (env.Kind != KmhProtocol.Kind.TreasuryDepositSilver && env.Kind != KmhProtocol.Kind.TreasuryDepositItem)) return false;
            string token = env.GetString("deposit_token") ?? "";
            if (token.Length == 0 || !TreasuryStore.IsClientTxnId(env.GetString("txn_id") ?? "")) return false;
            if (!_preflight.TryGetValue(token, out PreApproval a) || !ReferenceEquals(a.Owner, client)) return false;
            if (!a.Parked)
            {
                if (a.LateUntilTicks < DateTime.UtcNow.Ticks) return false;
                PreApproval held = a;
                held.Parked = true;
                if (!_preflight.TryUpdate(token, held, a)) return false;
            }
            bool fresh;
            lock (_parkLock)
            {
                fresh = !_parked.ContainsKey(token);
                if (fresh)
                {
                    if (!_heldRows.ContainsKey(token) && OpenHeldRow(a, env) is Transactions.KmhTransaction row) _heldRows[token] = row;
                    _parked[token] = (client, env);
                }
            }
            if (fresh) KmhRouter.Notify(client, "neutral", "Server maintenance is running - your deposit lands as soon as it ends.");
            Drain();
            return true;
        }

        // What the approval approved is the escrow; the deposit itself is kept as sent, for the same handler to run at boot.
        private static Transactions.KmhTransaction OpenHeldRow(PreApproval a, KmhEnvelope env, string why = "held through maintenance")
        {
            string txn = env.GetString("txn_id") ?? "";
            string what = a.Kind == "item" ? $"x{a.Qty} {a.ItemDefName}" : $"{a.Amount} silver";
            var t = Transactions.KmhTransaction.Create(a.User, "colony", Transactions.KmhTxType.Deposit, env.Serialize());
            t.RequestKey  = txn;
            t.Destination = "personal_treasury";
            t.TargetKind  = Transactions.KmhTransactionRepository.TargetHeldDeposit;
            t.Validated   = $"deposit of {what} {why} (txn {txn})";
            if (a.Kind == "item") t.EscrowItems[a.ItemDefName ?? ""] = a.Qty;
            else t.EscrowSilver = a.Amount;
            t.Advance(Transactions.KmhTxState.Validating);
            if (Transactions.KmhTransactionRepository.Add(t)) return t;
            ServerLog.Error($"Treasury: {a.User}'s {t.Validated} could not be written down - it lands when maintenance ends, but a crash before then loses it.");
            return null;
        }

        private static void Drain()
        {
            if (System.Threading.Interlocked.CompareExchange(ref _draining, 1, 0) != 0) return;
            System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    while (!_parked.IsEmpty)
                    {
                        if (Maintenance.KmhMaintenanceGate.IsActive) { await System.Threading.Tasks.Task.Delay(250).ConfigureAwait(false); continue; }
                        LandParked(pastGate: false);
                    }
                }
                finally
                {
                    System.Threading.Volatile.Write(ref _draining, 0);
                    if (!_parked.IsEmpty) Drain();
                }
            });
        }

        private static void LandParked(bool pastGate)
        {
            foreach (string token in _parked.Keys)
            {
                if (!_parked.TryRemove(token, out var p)) continue;
                _heldRows.TryGetValue(token, out Transactions.KmhTransaction row);
                // A reset closes the rows it destroys, held deposits with every vault, so this one no longer lands.
                if (row != null && Transactions.KmhTxStateMachine.IsTerminal(row.State))
                {
                    _heldRows.TryRemove(token, out _);
                    _preflight.TryRemove(token, out _);
                    ServerLog.Warn($"Treasury: {row.Player}'s {row.Validated} was closed by a reset and does not land.");
                    continue;
                }
                bool was = _landingHeld;
                _landingHeld = true;
                try { KmhRouter.Redeliver(p.Client, p.Env, pastGate); }
                catch (Exception ex) { ServerLog.Error("Treasury: a deposit held through maintenance failed to run", ex); }
                finally { _landingHeld = was; }
                // Spent if it landed; otherwise it can never be used again, so it stops counting as open.
                if (_parked.ContainsKey(token)) continue;
                _preflight.TryRemove(token, out _);
                if (_heldRows.TryRemove(token, out row)) CloseHeldRow(row);
            }
        }

        // Landed: settled. Refused by a rule: closed and named for staff. Not written because a store is failing: left
        // open, so the next start lands it.
        private static bool? CloseHeldRow(Transactions.KmhTransaction row)
        {
            if (TreasuryStore.KnowsTxn(row.Player, row.RequestKey))
            {
                row.Requested = "";
                row.Advance(Transactions.KmhTxState.Reserved);
                Transactions.KmhTransactionRepository.Settle(row);
                return true;
            }
            if (Persistence.JsonFileStore.AnyStoreUnsaved)
            {
                ServerLog.Error($"Treasury: {row.Player}'s {row.Validated} could not be written while a store is failing - transaction {row.Id} stays open and lands at the next start.");
                return null;
            }
            ServerLog.Error($"Treasury: {row.Player}'s {row.Validated} was refused when it landed (see the lines above). "
                          + "Its goods already left the colony: unless they were held for staff, credit it by hand.");
            row.Requested = "";
            Transactions.KmhTransactionRepository.Abort(row);
            return false;
        }

        // Boot's pass over a hold a crash cut short: the drain's own landing, through the same handler and router rules.
        // True landed, false refused, null left open (unreadable, or a store could not be written).
        internal static bool? LandHeldRow(Transactions.KmhTransaction t)
        {
            KmhEnvelope env = KmhEnvelope.TryParse(t?.Requested);
            string token = env?.GetString("deposit_token") ?? "";
            bool silver = env?.Kind == KmhProtocol.Kind.TreasuryDepositSilver;
            if (t == null || token.Length == 0 || string.IsNullOrEmpty(t.Player) || (!silver && env.Kind != KmhProtocol.Kind.TreasuryDepositItem))
            {
                ServerLog.Error($"Treasury: held deposit transaction {t?.Id} cannot be read - left open for staff ('kmh recover list').");
                return null;
            }
            if (!TreasuryStore.KnowsTxn(t.Player, t.RequestKey))
            {
                string off = Features.FeaturesConfig.Current.FirstDisabled(Features.FeaturesConfig.FeaturesForKind(env.Kind));
                string frozen = Features.Moderation.KmhEconomyGuard.RefusalFor(t.Player, env.Kind);
                if (off != null || frozen != null)
                {
                    ServerLog.Error($"Treasury: {t.Player}'s {t.Validated} did not land after the restart ({(off != null ? off + " is disabled" : "the account is frozen by staff")}) "
                                  + "- its goods already left the colony, so credit it by hand once that is resolved.");
                    t.Requested = "";
                    Transactions.KmhTransactionRepository.Abort(t);
                    return false;
                }
                string def = "";
                int qty = 0;
                foreach (KeyValuePair<string, int> kv in t.EscrowItems) { def = kv.Key; qty = kv.Value; }
                long now = DateTime.UtcNow.Ticks;
                _preflight[token] = new PreApproval { User = t.Player, Kind = silver ? "silver" : "item", Amount = t.EscrowSilver, ItemDefName = def, Qty = qty,
                    ExpiryTicks = now + TimeSpan.FromSeconds(PreflightTtlSeconds).Ticks, LateUntilTicks = now + LateWindow.Ticks, Owner = null, Parked = true };
                _landingHeld = true;
                try { PerUser(null, t.Player, silver ? (Action<ServerClient, string, KmhEnvelope>)OnDepositSilver : OnDepositItem, env); }
                catch (Exception ex) { ServerLog.Error($"Treasury: {t.Player}'s {t.Validated} failed to land after the restart", ex); }
                finally { _landingHeld = false; _preflight.TryRemove(token, out _); }
                if (TreasuryStore.KnowsTxn(t.Player, t.RequestKey)) ServerLog.Info($"Treasury: {t.Player}'s {t.Validated} landed after the restart.");
            }
            return CloseHeldRow(t);
        }

        // A forced kill: what was held in memory is gone, spent approvals with it; the rows on disk are not.
        internal static void ForgetHeldForTest()
        {
            foreach (string token in _parked.Keys) _preflight.TryRemove(token, out _);
            _parked.Clear();
            _heldRows.Clear();
            _spent.Clear();
        }

        internal static int OpenHeldRows()
        {
            int n = 0;
            foreach (Transactions.KmhTransaction t in Transactions.KmhTransactionRepository.Pending())
                if (t.TargetKind == Transactions.KmhTransactionRepository.TargetHeldDeposit) n++;
            return n;
        }

        // A stop never ends maintenance, so what it holds lands before the stores are written. The drain may hold one it
        // took as the gate closed, and parks it again within its 250 ms tick, so this waits for the drain too.
        internal static void LandHeld()
        {
            DateTime until = DateTime.UtcNow.AddSeconds(1);
            while (true)
            {
                LandParked(pastGate: true);
                if ((_parked.IsEmpty && System.Threading.Volatile.Read(ref _draining) == 0) || DateTime.UtcNow >= until) break;
                System.Threading.Thread.Sleep(50);
            }
            foreach (KeyValuePair<string, (ServerClient Client, KmhEnvelope Env)> kv in _parked)
            {
                var p = kv.Value;
                bool written = _heldRows.TryGetValue(kv.Key, out Transactions.KmhTransaction row) && !Transactions.KmhTxStateMachine.IsTerminal(row.State);
                ServerLog.Error($"Treasury: {p.Client?.GetData<UserFile>()?.Username}'s approved deposit " + (p.Env.Kind == KmhProtocol.Kind.TreasuryDepositSilver
                    ? $"of {p.Env.GetInt("amount", 0)} silver" : $"of x{p.Env.GetInt("qty", 0)} {p.Env.GetString("item_def_name")}")
                    + $" (txn {p.Env.GetString("txn_id")}) did not land before the stop; "
                    + (written ? $"transaction {row.Id} holds it and it lands when the server starts again." : "its goods already left the colony, so credit it by hand."));
            }
        }

        // Spent approvals, kept for the late window: the same deposit arriving twice is already done, any other use a replay.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Txn, long Until)> _spent
            = new System.Collections.Concurrent.ConcurrentDictionary<string, (string Txn, long Until)>();

        internal enum ApprovalUse { None, Fresh, Late, Spent }

        // The daily limit is checked, then recorded after the commit, so two of one player's deposits arriving
        // together both passed it. Locked per player, so nobody else waits.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> _depositLocks
            = new System.Collections.Concurrent.ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        internal static object DepositLockFor(string user) => _depositLocks.GetOrAdd(user ?? "", _ => new object());

        private static void PerUser(ServerClient client, Action<ServerClient, string, KmhEnvelope> handler, KmhEnvelope env)
            => PerUser(client, client?.GetData<UserFile>()?.Username, handler, env);

        // The account is passed in, so boot can land a held deposit for a player who is not connected.
        private static void PerUser(ServerClient client, string user, Action<ServerClient, string, KmhEnvelope> handler, KmhEnvelope env)
        {
            if (string.IsNullOrEmpty(user)) { handler(client, user, env); return; }
            lock (DepositLockFor(user)) handler(client, user, env);
        }

        internal static Action<string> AfterLimitCheckForTest;

        private static void OnDepositPreflight(ServerClient client, KmhEnvelope env)
        {
            string username = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(username)) return;
            string reqId = env?.GetString("req_id") ?? "";
            string kind  = env?.GetString("kind") ?? "silver";
            bool   isItem   = kind == "item";
            long   amount   = isItem ? 0 : (env?.GetInt("amount", 0) ?? 0);
            string itemDef  = isItem ? (env?.GetString("item_def_name") ?? "") : "";
            int    qty      = isItem ? (env?.GetInt("qty", 0) ?? 0) : 0;
            bool   isPayload= env?.GetBool("is_payload", false) ?? false;

            // Before the client pulls goods out of the colony, which is what the preflight is for.
            if (!HasAccess(client, username)) { DenyPreflight(client, reqId, "The treasury is not open.", false); return; }

            // Checked and issued as one step, or two approvals in flight each fit under the limit.
            string token = null, reason; bool needsPayload;
            lock (DepositLockFor(username))
                if (CheckDepositAllowed(username, isItem, amount, itemDef, qty, isPayload, env, out reason, out needsPayload))
                    token = IssuePreflight(client, username, kind, amount, itemDef, qty);
            if (token != null)
            {
                ReapPreflight();
                KmhRouter.SendTo(client, KmhProtocol.Kind.TreasuryDepositApproval, new { req_id = reqId, ok = true, token, ttl = PreflightTtlSeconds });
            }
            // needs_payload marks the compact-safety rejection so the client retries via the payload path, not gives up.
            else DenyPreflight(client, reqId, reason, needsPayload);
        }

        private static void DenyPreflight(ServerClient client, string reqId, string reason, bool needsPayload)
            => KmhRouter.SendTo(client, KmhProtocol.Kind.TreasuryDepositApproval,
                new { req_id = reqId, ok = false, reason = reason ?? "Deposit not allowed right now.", needs_payload = needsPayload });

        private static string IssuePreflight(ServerClient client, string user, string kind, long amount, string itemDef, int qty)
        {
            string token = System.Guid.NewGuid().ToString("N");
            long now = DateTime.UtcNow.Ticks;
            _preflight[token] = new PreApproval { User = user, Kind = kind, Amount = amount, ItemDefName = itemDef, Qty = qty,
                ExpiryTicks = now + TimeSpan.FromSeconds(PreflightTtlSeconds).Ticks, LateUntilTicks = now + LateWindow.Ticks, Owner = client };
            return token;
        }

        // Read-only, so a preflight can answer without moving anything.
        private static bool CheckDepositAllowed(string username, bool isItem, long silver, string itemDef, int qty, bool isPayload, KmhEnvelope env, out string reason, out bool needsPayload)
        {
            reason = null;
            needsPayload = false;
            var cfg = Features.Economy.EconomyConfig.Current;

            // A non-positive approval would sit in ReservedValue and cancel the daily limit's count of real ones.
            if (isItem ? qty <= 0 : silver <= 0) { reason = "There is nothing to deposit."; return false; }

            // Refused before the client removes anything, or parking the goods in recovery duplicates what it still holds.
            if (TooManyUnconfirmed(username, out string backlog)) { reason = backlog; return false; }
            // Late approvals stay claimable, so how many one player may hold open is bounded.
            if (OpenApprovals(username) >= MaxOpenApprovals)
            { reason = "Several approved deposits have not arrived yet - wait for them before asking again."; return false; }

            if (!isItem)
            {
                long cap = cfg.Treasury.MaxSilverDepositPerTx;
                if (cap > 0 && silver > cap) { reason = $"That deposit is over the per-deposit limit ({Util.SilverFmt.Format(cap)})."; return false; }
            }
            else
            {
                int qtyCap = cfg.Treasury.MaxItemDepositQtyPerTx;
                if (qtyCap > 0 && qty > qtyCap) { reason = $"That item deposit is over the per-deposit limit ({qtyCap})."; return false; }
                if (!Util.KmhSafe.IsItemKey(itemDef)) { reason = "That isn't an item this server can store."; return false; }
                // Checked before the client takes the goods out: at commit a new kind past the cap has nowhere to go.
                if (!isPayload && TreasuryStore.NewItemKeyOverCap(username, itemDef))
                { reason = $"Your vault already holds {TreasuryStore.MaxItemKeysPerVault} kinds of item - withdraw some first."; return false; }
                // Before capture only the unit count is known. No admissible deposit can have
                // more payloads than either its units or the per-deposit payload limit.
                if (isPayload && (reason = TreasuryStore.SavedRoomRefusal(username, TreasuryStore.SavedCharsHeadroom,
                        Math.Min(qty, MaxPayloadsPerDeposit))) != null) return false;
                // Not needs_payload: the full-state path would take it as an item just the same.
                if (Items.KmhItemSafety.IsSilverDef(itemDef)) { reason = Items.KmhItemSafety.SilverAsItemRefusal; return false; }
                if (!isPayload && !Items.KmhItemSafety.IsCompactDepositSafe(Util.ItemKey.DefOf(itemDef), out reason)) { needsPayload = true; return false; }
            }
            Features.Economy.EconomyContext ctx = Features.Economy.EconomyContext.FromEnvelope(env);
            if (!Features.Economy.EconomyAccess.CheckAccess(username, false, false, isItem, ctx, out reason)) return false;
            if (Features.Economy.EconomyAccess.OnCooldown(username, false, out int cd)) { reason = $"Deposit is on cooldown - wait {cd}s."; return false; }
            if (!isItem)
            {
                int fee = Features.Economy.EconomyAccess.DepositFeeOn((int)silver);
                if (Features.Economy.EconomyAccess.WouldExceedCap(false, TreasuryStore.GetPersonalSilver(username), (int)silver - fee, out reason)) return false;
            }
            // Last, so a deposit refused for any other reason never reaches staff as a limit hit.
            long value = isItem ? Features.Moderation.KmhEconomyGuard.ValueOfItem(itemDef, qty) : silver;
            if (!Features.Moderation.KmhEconomyGuard.AllowsDeposit(username, value, ReservedValue(username),
                    isItem ? $"x{qty} {itemDef}" : $"{silver} silver", Features.Moderation.KmhEconomyGuard.AtPreflight, out reason))
                return false;
            // An unspent approval starts the cooldown too: a deposit carrying one skips the gate, so approvals
            // asked for back to back all landed inside it.
            if (Features.Economy.EconomyAccess.Policy.DepositCooldownSec > 0 && HasOutstandingPreflight(username))
            { reason = "Your last approved deposit has not arrived yet - wait a moment."; return false; }
            AfterPreflightCheckForTest?.Invoke(username);
            return true;
        }

        internal static Action<string> AfterPreflightCheckForTest;
        internal static void PreflightForTest(ServerClient client, KmhEnvelope env) => OnDepositPreflight(client, env);

        private static bool HasOutstandingPreflight(string username)
        {
            long now = DateTime.UtcNow.Ticks;
            foreach (var kv in _preflight)
                if (kv.Value.ExpiryTicks >= now && string.Equals(kv.Value.User, username, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Approved for this account but not yet sent, so two approvals in flight cannot each fit under the daily limit;
        // late ones count too, or approvals left to go late could be piled past it.
        private static long ReservedValue(string username)
        {
            long now = DateTime.UtcNow.Ticks, sum = 0;
            foreach (var kv in _preflight)
            {
                PreApproval a = kv.Value;
                if (a.LateUntilTicks < now || !string.Equals(a.User, username, StringComparison.OrdinalIgnoreCase)) continue;
                long v = Math.Max(0, a.Kind == "item" ? Features.Moderation.KmhEconomyGuard.ValueOfItem(a.ItemDefName, a.Qty) : a.Amount);
                sum = v > long.MaxValue - sum ? long.MaxValue : sum + v;
            }
            return sum;
        }

        // Test seam: an approval waives the cooldown and the per-deposit cap, so prove who may spend one.
        internal static long ReservedValueForTest(string user) => ReservedValue(user);

        internal static string IssuePreflightForTest(ServerClient client, string user, string kind, long amount, string itemDef, int qty)
            => IssuePreflight(client, user, kind, amount, itemDef, qty);

        internal static bool ConsumePreflightForTest(ServerClient client, string user, string kind, long amount, string itemDef, int qty, string token)
            => TryConsumePreflight(client, user, kind, amount, itemDef, qty, token, "", out _) is ApprovalUse.Fresh or ApprovalUse.Late;

        internal static int OutstandingPreflightForTest => _preflight.Count;
        internal static bool ItemPreflightForTest(string user, string itemDef, int qty, bool isPayload, out string reason, out bool needsPayload)
            => CheckDepositAllowed(user, true, 0, itemDef, qty, isPayload, null, out reason, out needsPayload);
        internal static void DepositItemForTest(ServerClient client, KmhEnvelope env) => PerUser(client, OnDepositItem, env);
        internal static void ConfirmForTest(ServerClient client, KmhEnvelope env) => OnDepositConfirm(client, env);
        internal static void ReconcileForTest(ServerClient client, KmhEnvelope env) => OnDepositReconcile(client, env);
        internal static bool SilverPreflightForTest(string user, long amount, out string reason)
            => CheckDepositAllowed(user, false, amount, "", 0, false, null, out reason, out _);
        internal static void DepositSilverForTest(ServerClient client, KmhEnvelope env) => PerUser(client, OnDepositSilver, env);
        internal static void ReapPreflightForTest() => ReapPreflight();

        private static int OpenApprovals(string username)
        {
            long now = DateTime.UtcNow.Ticks;
            int n = 0;
            foreach (var kv in _preflight)
                if ((kv.Value.LateUntilTicks >= now || kv.Value.Parked) && string.Equals(kv.Value.User, username, StringComparison.OrdinalIgnoreCase)) n++;
            return n;
        }

        // Fresh or late, an approval completes only on the session it was given to, for exactly what it approved, once.
        // A mismatch leaves it in place for its own deposit, so a wrong or foreign attempt cannot burn an honest one.
        private static ApprovalUse TryConsumePreflight(ServerClient client, string username, string kind, long amount, string itemDef,
                                                       int qty, string token, string txnId, out string spentTxn)
        {
            spentTxn = null;
            if (string.IsNullOrEmpty(token)) return ApprovalUse.None;
            if (_spent.TryGetValue(token, out var spent)) { spentTxn = spent.Txn; return ApprovalUse.Spent; }
            if (!_preflight.TryGetValue(token, out PreApproval a)) return ApprovalUse.None;
            long now = DateTime.UtcNow.Ticks;
            if ((a.LateUntilTicks < now && !a.Parked) || !ReferenceEquals(a.Owner, client)
                || !string.Equals(a.User, username, StringComparison.OrdinalIgnoreCase) || a.Kind != kind
                || a.Amount != amount || a.Qty != qty || !string.Equals(a.ItemDefName ?? "", itemDef ?? "", StringComparison.OrdinalIgnoreCase))
                return ApprovalUse.None;
            // Only the caller that removes this exact approval spends it, even under a race.
            if (!_preflight.TryRemove(new KeyValuePair<string, PreApproval>(token, a))) return ApprovalUse.None;
            _spent[token] = (txnId ?? "", now + LateWindow.Ticks);
            return now <= a.ExpiryTicks ? ApprovalUse.Fresh : ApprovalUse.Late;
        }

        // Both deposit kinds ask here. A spent approval is answered at once: the same deposit again is already done,
        // any other is refused with no grant-back (a replaying client may never have removed anything).
        private static bool Approved(ServerClient client, string username, string kind, long amount, string itemDef, int qty,
                                     KmhEnvelope env, string txnId, out bool answered)
        {
            answered = false;
            switch (TryConsumePreflight(client, username, kind, amount, itemDef, qty, env?.GetString("deposit_token") ?? "", txnId, out string spentTxn))
            {
                case ApprovalUse.Fresh: return true;
                case ApprovalUse.Late:
                    ServerLog.Info($"Treasury: {username}'s deposit arrived after its approval's {PreflightTtlSeconds}s - completed once, on the approving session.");
                    return true;
                case ApprovalUse.Spent:
                    answered = true;
                    if (!string.Equals(spentTxn, txnId ?? "", StringComparison.Ordinal))
                    {
                        ServerLog.Warn($"Treasury: {username} reused a spent deposit approval for another deposit - refused (possible replay)");
                        KmhRouter.Notify(client, "negative", "That deposit approval was already used.");
                    }
                    SendSnapshotTo(client);
                    return false;
                default: return false;
            }
        }

        private static void ReapPreflight()
        {
            long now = DateTime.UtcNow.Ticks;
            foreach (var kv in _preflight)
                // Dropped with the session too, so an approval never outlives the connection it was given to,
                // unless its deposit already arrived and only waits for maintenance to end.
                if (!kv.Value.Parked && (kv.Value.LateUntilTicks < now || !KmhRouter.IsLive(kv.Value.Owner))) _preflight.TryRemove(kv.Key, out _);
            foreach (var kv in _spent)
                if (kv.Value.Until < now) _spent.TryRemove(kv.Key, out _);
        }

        internal static void AgePreflightForTest(string token, TimeSpan by)
        {
            if (!_preflight.TryGetValue(token, out PreApproval a)) return;
            a.ExpiryTicks -= by.Ticks;
            a.LateUntilTicks -= by.Ticks;
            _preflight[token] = a;
        }

        // Only reconcile acts on a true result; the confirm path has no complete durable set to compare against.
        private static bool NoteSaveGeneration(string username, KmhEnvelope env, string source)
        {
            long gen = env?.GetLong("epoch", 0) ?? 0;
            if (gen <= 0) return false;                       // client doesn't report one - never treated as a rollback
            string ledger = LedgerOf(env);
            long seen = TreasuryStore.NoteSaveGeneration(username, gen, ledger);
            if (!TreasuryStore.SaveGenerationWentBackwards(seen, gen)) return false;
            // Without a ledger id a generation spans every colony, so a different colony also reports a low number.
            ServerLog.Error($"Treasury: {username} reported save generation {gen} after trusted generation {seen} on {source}" +
                            (ledger.Length > 0 ? $" for colony ledger {ledger.Substring(0, 8)} - that colony loaded an older save." : " - possible rollback or a different save.") +
                            $" Backwards state was NOT accepted (still trusting {seen}). Review with 'kmh audit-player {username}'.");
            return true;
        }

        // The colony a confirm or reconcile speaks for; "" from an older client or a save made before ledgers had ids.
        private static string LedgerOf(KmhEnvelope env) => TreasuryStore.LedgerIdOrEmpty(env?.GetString("ledger"));

        // One connection carries one loaded colony; what it last reported stamps the deposits it opens.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ServerClient, string> _connLedger
            = new System.Runtime.CompilerServices.ConditionalWeakTable<ServerClient, string>();

        internal static void NoteConnectionLedger(ServerClient client, string ledger)
        {
            if (client != null && !string.IsNullOrEmpty(ledger)) _connLedger.AddOrUpdate(client, ledger);
        }

        internal static string ConnectionLedger(ServerClient client)
            => client != null && _connLedger.TryGetValue(client, out string l) ? l : "";

        // An approved deposit's goods already left the colony: a vault write that failed holds it for the next start instead of dropping it.
        internal static bool HoldUnrecorded(ServerClient client, string username, string kind, long amount, string itemDef, int qty, KmhEnvelope env)
        {
            string txn = env?.GetString("txn_id") ?? "";
            if (_landingHeld || env == null || TreasuryStore.KnowsTxn(username, txn)) return false;
            var a = new PreApproval { User = username, Kind = kind, Amount = amount, ItemDefName = itemDef ?? "", Qty = qty };
            if (OpenHeldRow(a, env, "held after the vault could not be written") == null) return false;
            ServerLog.Error($"Treasury: {username}'s approved deposit (txn {txn}) could not be written to the vault - held, it lands at the next start.");
            KmhRouter.Notify(client, "neutral", "The server could not record your deposit just now. It is kept safe and lands when the server next starts.");
            return true;
        }

        private static void OnDepositConfirm(ServerClient client, KmhEnvelope env)
        {
            string username = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(username)) return;
            System.Collections.Generic.List<string> ids = env?.GetStringList("txn_ids");
            NoteSaveGeneration(username, env, "confirm");
            NoteConnectionLedger(client, LedgerOf(env));
            int committed = TreasuryStore.ConfirmDeposits(username, ids, LedgerOf(env), env?.GetLong("epoch", 0) ?? 0);
            TreasuryStore.PersistSaveGeneration();
            if (committed > 0)
            {
                ServerLog.Info($"Treasury: {username} confirmed {committed} durable deposit(s) - now spendable.");
                SendSnapshotTo(client);
            }
        }

        private static void OnDepositReconcile(ServerClient client, KmhEnvelope env)
        {
            string username = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(username)) return;
            System.Collections.Generic.List<string> ids = env?.GetStringList("committed") ?? new System.Collections.Generic.List<string>();
            // Goods already removed but not yet saved must not be reverted; an older client omits this and uses the grace window.
            System.Collections.Generic.List<string> unsaved = env?.GetStringList("pending") ?? new System.Collections.Generic.List<string>();
            bool rolledBack = NoteSaveGeneration(username, env, "reconcile");
            string ledger = LedgerOf(env);
            NoteConnectionLedger(client, ledger);
            long gen = env?.GetLong("epoch", 0) ?? 0;
            (int committed, int reverted) = TreasuryStore.ReconcileDeposits(username, ids, unsaved, ReconcileGraceSeconds, ledger, gen);

            // Gated on an observed rollback, or a client merely omitting an id would cost a player their vault.
            int undone = 0, flagged = 0;
            if (rolledBack)
                (undone, flagged) = TreasuryStore.ReverseRolledBackCommits(username, ids, unsaved, ReconcileGraceSeconds, ledger, gen);
            TreasuryStore.PersistSaveGeneration();

            if (committed > 0 || reverted > 0 || undone > 0 || flagged > 0)
            {
                ServerLog.Info($"Treasury: reconciled {username} deposits - {committed} committed, {reverted} reverted (local rollback)" +
                               (undone + flagged > 0 ? $", {undone} committed deposit(s) undone, {flagged} flagged" : "") + ".");
                SendSnapshotTo(client);
            }
            // Otherwise the vault just looks emptier after a crash, with nothing saying why.
            if (undone > 0)
                KmhRouter.Notify(client, "neutral", $"Your game loaded an older save, so {undone} treasury deposit(s) made after it were undone - those goods are back in your colony.");
        }

        // The only kind that may charge; Request stays free because it is also the auto-refresh.
        private static void OnOpen(ServerClient client, KmhEnvelope env)
        {
            string username = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(username)) return;

            // A retried packet or a double click answers the first outcome again rather than debiting twice.
            var op = new Security.KmhOpClaim("treasury.open", username, env);
            if (!op.Begin()) { SendAccessTo(client, username, 0, ""); return; }

            TreasuryAccess.Result r = TreasuryAccess.Open(username, DateTime.UtcNow.Ticks, out int charged, out long balance);
            if (r == TreasuryAccess.Result.InsufficientSilver)
            {
                // The id must work again once they have the silver, or a top-up stays locked out.
                op.Release();
                int fee = Features.Economy.EconomyConfig.Current.Treasury.AccessFeeSilver;
                KmhRouter.Notify(client, "negative",
                    $"Opening the treasury costs {Util.SilverFmt.Format(fee)}; your vault holds {Util.SilverFmt.Format(balance)}.");
                SendAccessTo(client, username, 0, "insufficient_silver");
                return;
            }

            if (charged > 0)
                KmhRouter.Notify(client, "neutral",
                    $"Treasury access fee: {Util.SilverFmt.Format(charged)}. Open for {(int)TreasuryAccess.Lease.TotalMinutes} minutes.");
            SendAccessTo(client, username, charged, r.ToString());
            SendSnapshotTo(client);
        }

        private static void SendAccessTo(ServerClient client, string username, int charged, string result)
            => KmhRouter.SendTo(client, KmhProtocol.Kind.TreasuryAccess, new
            {
                ok            = TreasuryAccess.Has(username),
                fee           = Features.Economy.EconomyConfig.Current.Treasury.AccessFeeSilver,
                charged,
                result,
                expires_at    = TreasuryAccess.ExpiresAtUnix(username),
                lease_minutes = (int)TreasuryAccess.Lease.TotalMinutes,
            });

        private static void OnRequest(ServerClient client, KmhEnvelope env)
        {
            SendSnapshotTo(client);
        }

        // Always true with no fee configured, so an unset server behaves as it always did.
        internal static bool HasAccess(ServerClient client, string username)
        {
            if (TreasuryAccess.Has(username))
            {
                int late = TreasuryAccess.SettleWaived(username);
                if (late > 0)
                    KmhRouter.Notify(client, "neutral", $"Treasury access fee: {Util.SilverFmt.Format(late)} (this session opened on an empty vault).");
                return true;
            }
            KmhRouter.Notify(client, "negative",
                $"Open the treasury first - access costs {Util.SilverFmt.Format(Features.Economy.EconomyConfig.Current.Treasury.AccessFeeSilver)}.");
            SendAccessTo(client, username, 0, "closed");
            return false;
        }

        // Every supported client (v1.2.0 and later) names its deposit with a fresh 32-character id; one without a usable
        // name is a retired or modified client, whose immediate credit skipped the durable-save hold. Refused before
        // anything moves, the approval it may carry included, by the same rule the pending store applies.
        private static bool RefuseUnnamedDeposit(ServerClient client, string username, string txnId, string what)
        {
            if (TreasuryStore.IsClientTxnId(txnId)) return false;
            if (KmhRouter.MayLog(client, "deposit-unnamed"))
                ServerLog.Warn($"Treasury: {username} sent a deposit of {what} without a usable transaction id - refused (an outdated or modified client).");
            KmhRouter.Notify(client, "negative", "That deposit was refused: update Colony Nexus to deposit into the treasury.");
            SendSnapshotTo(client);
            return true;
        }

        private static void OnDepositSilver(ServerClient client, string username, KmhEnvelope env)
        {
            int    amount   = env?.GetInt("amount", 0) ?? 0;
            if (amount <= 0)
            {
                ServerLog.Verbose($"Treasury deposit_silver rejected (amount={amount}) for {username}");
                return;
            }
            string txnId = env?.GetString("txn_id") ?? "";
            if (RefuseUnnamedDeposit(client, username, txnId, $"{amount} silver")) return;
            // A preflight token skips the re-checks; without one each is asked here, and a refusal parks nothing.
            bool preApproved = Approved(client, username, "silver", amount, "", 0, env, txnId, out bool answered);
            if (answered) return;
            long cap = Features.Economy.EconomyConfig.Current.Treasury.MaxSilverDepositPerTx;
            if (!preApproved && cap > 0 && amount > cap)
            {
                // No grant-back: a modified client may never have removed the silver, so returning it could mint.
                ServerLog.Warn($"Treasury: {username} deposit_silver {amount}s REJECTED - over cap {cap}s (possible cheat)");
                KmhRouter.Notify(client, "negative", $"That deposit is over the server's per-deposit limit ({Util.SilverFmt.Format(cap)}).");
                SendSnapshotTo(client);
                return;
            }
            // Every current client asks first, so an unapproved deposit is never parked: it may never have left the colony.
            if (!preApproved && !Features.Moderation.KmhEconomyGuard.AllowsDeposit(username, amount, ReservedValue(username), $"{amount} silver",
                    Features.Moderation.KmhEconomyGuard.NoApproval, out string limitWhy))
            {
                ServerLog.Warn($"Treasury: {username} deposit_silver {amount}s REJECTED - over the daily deposit limit without an approval (possible cheat)");
                KmhRouter.Notify(client, "negative", limitWhy);
                SendSnapshotTo(client);
                return;
            }
            AfterLimitCheckForTest?.Invoke(username);
            // Refused, never parked in Recovery: without an approval the silver may never have left the colony.
            if (!preApproved && !Gate(client, username, isWithdraw: false, isGuild: false, isItem: false, env)) return;
            int fee = Features.Economy.EconomyAccess.DepositFeeOn(amount);
            int net = amount - fee;
            if (!preApproved && Features.Economy.EconomyAccess.WouldExceedCap(false, TreasuryStore.GetPersonalSilver(username), net, out string capReason))
            { KmhRouter.Notify(client, "negative", capReason); SendSnapshotTo(client); return; }

            // Held pending until the save confirms, and the fee rides along so it only lands if the deposit commits.
            if (Features.Economy.EconomyConfig.Current.Treasury.RequireDurableLocalSave || _landingHeld)
            {
                // An approval was counted against this limit when given, and its silver has already left the colony;
                // an unapproved one is refused before anything is parked.
                if (!preApproved && TooManyUnconfirmed(username, out string backlog))
                { KmhRouter.Notify(client, "negative", backlog); SendSnapshotTo(client); return; }
                if (TreasuryStore.BeginPendingDeposit(username, new Dto.PendingDeposit
                        { TxnId = txnId, Kind = Dto.PendingDeposit.KindSilver, Silver = net, Fee = fee, OpenedLedger = ConnectionLedger(client) }))
                {
                    ServerLog.Info($"Treasury: {username} deposit {net}s PENDING (txn {txnId}, fee {fee}s -> house pool on commit) - awaiting durable-save confirm");
                    NoteDeposit(username, amount);
                    Features.Economy.EconomyAccess.Audit(username, false, false, amount);
                }
                else if (preApproved) HoldUnrecorded(client, username, "silver", amount, "", 0, env);
                SendSnapshotTo(client);
                return;
            }
            // The fee is owed in the deposit's own commit, so a crash before the pool's save cannot lose it.
            if (TreasuryStore.DepositSilverOwingFee(username, net, fee, note: fee > 0 ? $"deposit (fee {fee}s)" : ""))
            {
                ServerLog.Info($"Treasury: {username} deposited {net}s (fee {fee}s -> house pool)");
                NoteDeposit(username, amount);
                Features.Economy.EconomyAccess.Audit(username, false, false, amount);
                SendSnapshotTo(client);
            }
        }

        // Pending-deposit safety is separate from this gate and applies regardless of what it answers.
        private static bool Gate(ServerClient client, string username, bool isWithdraw, bool isGuild, bool isItem, KmhEnvelope env)
        {
            // Server-side, so a client that never sends kmh.treasury.open cannot move value for free.
            if (!HasAccess(client, username)) return false;
            Features.Economy.EconomyContext ctx = Features.Economy.EconomyContext.FromEnvelope(env);
            if (!Features.Economy.EconomyAccess.CheckAccess(username, isWithdraw, isGuild, isItem, ctx, out string reason))
            {
                ServerLog.Verbose($"Treasury {(isWithdraw ? "withdraw" : "deposit")} denied for {username}: {reason}");
                KmhRouter.Notify(client, "negative", reason);
                SendSnapshotTo(client);
                return false;
            }
            if (Features.Economy.EconomyAccess.OnCooldown(username, isWithdraw, out int cdSec))
            {
                KmhRouter.Notify(client, "negative", $"Treasury {(isWithdraw ? "withdraw" : "deposit")} is on cooldown - wait {cdSec}s.");
                SendSnapshotTo(client);
                return false;
            }
            if (isWithdraw && Delivery.DeliveryStore.TooManyOwed(username, out string owedWhy))
            {
                KmhRouter.Notify(client, "negative", owedWhy);
                SendSnapshotTo(client);
                return false;
            }
            return true;
        }

        internal static bool WouldRefuseForBacklogForTest(string username, out string reason) => TooManyUnconfirmed(username, out reason);

        // Mint-safe: the value stays server-side, so a fabricated deposit only fills the queue and gains nothing.
        private static bool TooManyUnconfirmed(string username, out string reason)
        {
            reason = null;
            int cap = Features.Economy.EconomyConfig.Current.Treasury.MaxUnconfirmedPerPlayer;
            if (cap <= 0) return false;
            int open = TreasuryStore.UnconfirmedDepositCount(username);
            if (open < cap) return false;
            reason = $"Deposit paused: {open} earlier deposit(s) are still waiting for your game to save. "
                   + "Save your game to finalize them, then deposit again.";
            return true;
        }

        // An accepted deposit starts the cooldown and counts against the daily deposit limit.
        private static void NoteDeposit(string username, long value)
        {
            Features.Economy.EconomyAccess.RecordAction(username, false);
            Features.Moderation.KmhEconomyGuard.Record(username, value);
        }

        private static void OnWithdrawSilver(ServerClient client, KmhEnvelope env)
        {
            string username = client?.GetData<UserFile>()?.Username;
            int    amount   = env?.GetInt("amount", 0) ?? 0;
            if (amount <= 0) return;
            if (!Gate(client, username, isWithdraw: true, isGuild: false, isItem: false, env)) return;
            // Extension veto, asked before the debit so a denial has no side effects.
            KMH.Sdk.Server.Hooks.KmhHookVerdict wv = Extensibility.KmhHooks.Instance.CheckTreasuryWithdraw(
                new KMH.Sdk.Server.Hooks.KmhTreasuryWithdrawContext(username, isItem: false, itemDefName: "", quantity: 0, silverAmount: amount));
            if (wv.Denied) { KmhRouter.Notify(client, "negative", wv.Reason); return; }

            var op = new Security.KmhOpClaim("treasury.withdraw_silver", username, env);
            if (!op.Begin()) { SendSnapshotTo(client); return; }

            switch (WithdrawSilverToColony(username, amount, out Delivery.OutboundDelivery d))
            {
                case WithdrawOutcome.Delivered:
                    Features.Economy.EconomyAccess.RecordAction(username, true);
                    Features.Economy.EconomyAccess.Audit(username, true, false, amount);
                    Delivery.DeliveryHandler.Send(client, d);
                    break;
                case WithdrawOutcome.Compensated:
                    KmhRouter.Notify(client, "negative", "The server couldn't hand that over - the silver is back in your vault.");
                    break;
                case WithdrawOutcome.Unrecorded:
                    op.Release();
                    KmhRouter.Notify(client, "negative", "The server couldn't record that withdrawal - nothing was taken.");
                    break;
                case WithdrawOutcome.TooLarge:
                    op.Release();
                    KmhRouter.Notify(client, "negative",
                        $"Withdraw at most {Util.SilverFmt.Format(MaxSilverPerWithdrawal)} at a time - one delivery can't carry more. Nothing was taken.");
                    break;
                default:
                    op.Release();
                    ServerLog.Verbose($"Treasury withdraw_silver rejected (insufficient) for {username}");
                    KmhRouter.Notify(client, "negative", "Withdraw failed - not enough silver, or you've hit your guild withdraw limit.");
                    break;
            }
            // Corrects the client's optimistic UI.
            SendSnapshotTo(client);
        }

        internal enum WithdrawOutcome { Delivered, Insufficient, Unrecorded, Compensated, TooLarge }

        // 1,000 stacks of 500, the most one delivery builds: anything larger is debited and never lands.
        internal const int MaxSilverPerWithdrawal = 500_000;

        // The whole withdrawal without the connection, so a crash between any two of its steps can be driven. The row
        // comes first and the debit carries its take marker, so no step is ever unnamed; the fee is taken on the row.
        internal static WithdrawOutcome WithdrawSilverToColony(string username, int amount, out Delivery.OutboundDelivery delivery)
        {
            delivery = null;
            if (amount > MaxSilverPerWithdrawal) return WithdrawOutcome.TooLarge;
            Transactions.KmhTransaction t = Transactions.KmhTransactionRepository.OpenWithdrawal(username, $"withdraw {amount}s", amount, null);
            if (t == null) return WithdrawOutcome.Unrecorded;
            Delivery.DeliveryStore.AtWithdrawPhaseForTest?.Invoke("row-open");
            if (!TreasuryStore.WithdrawSilverForTxn(username, amount, t.TakeMarker, note: ""))
            {
                Transactions.KmhTransactionRepository.Abort(t);
                return WithdrawOutcome.Insufficient;
            }
            Delivery.DeliveryStore.AtWithdrawPhaseForTest?.Invoke("debited");

            // Withdraw fee: debited gross from the vault, net delivered, the difference credited to the house pool.
            int fee = Features.Economy.EconomyAccess.WithdrawFeeOn(amount);
            int net = amount - fee;
            delivery = Delivery.DeliveryStore.OweForWithdrawal(t, net, null, null, fee);
            if (delivery == null) return WithdrawOutcome.Compensated;
            ServerLog.Info($"Treasury: {username} withdrew {amount}s (fee {fee}s -> house pool, delivered {net}s)");
            return WithdrawOutcome.Delivered;
        }

        // Keyed per stack on the transaction, so a resent deposit finds its holds instead of holding twice.
        internal static int HoldRefusedPayloads(string username, List<Items.KmhThingPayload> payloads, string txnId)
        {
            int held = 0;
            for (int i = 0; i < (payloads?.Count ?? 0); i++)
            {
                long id = string.IsNullOrEmpty(txnId)
                    ? Recovery.RecoveryStore.HoldItem(username, payloads[i], "refused deposit", "approved deposit past the vault's saved-gear room")
                    : Recovery.RecoveryStore.HoldItemOnce(username, payloads[i], $"refused deposit {txnId} #{i}", "approved deposit past the vault's saved-gear room");
                if (id > 0) held++;
            }
            return held;
        }

        private static void OnDepositItem(ServerClient client, string username, KmhEnvelope env)
        {
            Dto.TreasuryItemRequest req = env?.DataAs<Dto.TreasuryItemRequest>();
            if (req == null) return;
            if (RefuseUnnamedDeposit(client, username, req.TxnId, $"x{req.Qty} {req.ItemDefName}")) return;
            bool preApproved = Approved(client, username, "item", 0, req.ItemDefName ?? "", req.Qty, env, req.TxnId, out bool answered);
            if (answered) return;
            int  qtyCap  = Features.Economy.EconomyConfig.Current.Treasury.MaxItemDepositQtyPerTx;
            bool durable = Features.Economy.EconomyConfig.Current.Treasury.RequireDurableLocalSave || _landingHeld;

            // Every count here is the client's claim, so it is checked before anything is parked or held, and a
            // preflight token (which approved a qty, not these stacks) waives none of it.
            string claimWhy = ItemClaimRefusal(req, qtyCap, out int total);
            if (claimWhy != null)
            {
                ServerLog.Warn($"Treasury: {username} item deposit REJECTED - {claimWhy} (possible cheat)");
                KmhRouter.Notify(client, "negative", claimWhy);
                SendSnapshotTo(client);
                return;
            }
            string roomWhy = req.Payloads != null && req.Payloads.Count > 0
                ? TreasuryStore.SavedRoomRefusal(username, TreasuryStore.SavedCharsOf(req.Payloads), req.Payloads.Count) : null;
            if (roomWhy != null)
            {
                ServerLog.Warn($"Treasury: {username} item deposit REJECTED - past the vault's room for saved gear ({roomWhy})");
                // Approved goods have already left the colony, so they are held for staff rather than lost.
                int held = preApproved ? HoldRefusedPayloads(username, req.Payloads, req.TxnId) : 0;
                KmhRouter.Notify(client, held > 0 ? "neutral" : "negative",
                    held > 0 ? roomWhy + $" The {held} stack(s) already taken are held for staff to return - nothing was lost." : roomWhy);
                SendSnapshotTo(client);
                return;
            }
            if (req.Payloads != null) foreach (Items.KmhThingPayload p in req.Payloads) Items.KmhItemSafety.MarkPlain(p);
            // An approval covered the item and count asked for; stacks worth more than that, or none asked for, are judged here.
            bool asPayloads = req.Payloads != null && req.Payloads.Count > 0;
            long value = asPayloads ? Features.Moderation.KmhEconomyGuard.ValueOfPayloads(req.Payloads)
                                    : Features.Moderation.KmhEconomyGuard.ValueOfItem(req.ItemDefName, req.Qty);
            bool pastApproval = preApproved && value > Features.Moderation.KmhEconomyGuard.ValueOfItem(req.ItemDefName, req.Qty);
            if ((!preApproved || pastApproval)
                && !Features.Moderation.KmhEconomyGuard.AllowsDeposit(username, value, ReservedValue(username), $"x{total} {req.ItemDefName}",
                       pastApproval ? Features.Moderation.KmhEconomyGuard.PastApproval : Features.Moderation.KmhEconomyGuard.NoApproval, out string limitWhy))
            {
                ServerLog.Warn($"Treasury: {username} item deposit REJECTED - over the daily deposit limit {(pastApproval ? "past its approval" : "without an approval")} (possible cheat)");
                KmhRouter.Notify(client, "negative", limitWhy);
                SendSnapshotTo(client);
                return;
            }
            // An approval was counted against this limit when given, and its goods have already left the colony.
            if (durable && !preApproved && TooManyUnconfirmed(username, out string backlog))
            { KmhRouter.Notify(client, "negative", backlog); SendSnapshotTo(client); return; }
            if (!preApproved && !Gate(client, username, isWithdraw: false, isGuild: false, isItem: true, env)) return;

            if (req.Payloads != null && req.Payloads.Count > 0)
            {
                TreasuryVaultFiles.Prestage(req.Payloads);
                if (durable)
                {
                    string defLabel = req.Payloads.Count > 0 ? (req.Payloads[0]?.DefName ?? "") : "";
                    if (TreasuryStore.BeginPendingDeposit(username, new Dto.PendingDeposit
                            { TxnId = req.TxnId, Kind = Dto.PendingDeposit.KindPayload, Payloads = req.Payloads, Qty = total, ItemDefName = defLabel,
                              OpenedLedger = ConnectionLedger(client) }))
                    {
                        ServerLog.Info($"Treasury: {username} payload deposit x{total} PENDING (txn {req.TxnId}) - awaiting durable-save confirm");
                        NoteDeposit(username, value);
                    }
                    else if (preApproved) HoldUnrecorded(client, username, "item", 0, req.ItemDefName, req.Qty, env);
                    SendSnapshotTo(client);
                    return;
                }
                int stored = TreasuryStore.DepositPayloads(username, req.Payloads, note: "");
                if (stored > 0)
                {
                    ServerLog.Info($"Treasury: {username} deposited x{stored} item(s) with full state.");
                    NoteDeposit(username, value);
                }
                SendSnapshotTo(client);
                return;
            }

            string itemDefName = req.ItemDefName ?? "";
            int    qty         = req.Qty;
            if (durable)
            {
                if (TreasuryStore.BeginPendingDeposit(username, new Dto.PendingDeposit
                        { TxnId = req.TxnId, Kind = Dto.PendingDeposit.KindItem, ItemDefName = itemDefName, Qty = qty, OpenedLedger = ConnectionLedger(client) }))
                {
                    ServerLog.Info($"Treasury: {username} deposit x{qty} {itemDefName} PENDING (txn {req.TxnId}) - awaiting durable-save confirm");
                    NoteDeposit(username, value);
                }
                else if (preApproved) HoldUnrecorded(client, username, "item", 0, itemDefName, qty, env);
                SendSnapshotTo(client);
                return;
            }
            if (TreasuryStore.DepositItem(username, itemDefName, qty, note: ""))
            {
                ServerLog.Info($"Treasury: {username} deposited x{qty} {itemDefName}");
                NoteDeposit(username, value);
                SendSnapshotTo(client);
            }
        }

        internal const int MaxPayloadsPerDeposit = 500;
        // One item's saved state; a modded item with many comps is a few tens of KB.
        internal const int MaxScribeChars = 256 * 1024;
        internal const int MaxStackLabelChars = 512, MaxStackWarnings = 8;

        // Stored in the vault beside the blob; real captures keep all of these short.
        private static bool ExtrasTooLong(Items.KmhThingPayload p)
        {
            if ((p.DisplayLabel ?? "").Length > MaxStackLabelChars || (p.Fingerprint ?? "").Length > 64 || (p.Fidelity ?? "").Length > 16) return true;
            if (p.Warnings == null) return false;
            if (p.Warnings.Count > MaxStackWarnings) return true;
            foreach (string w in p.Warnings) if ((w ?? "").Length > MaxStackLabelChars) return true;
            return false;
        }

        // Null when the claim is acceptable. Stacks below one are refused rather than clamped, and the sum is wide,
        // so neither a negative stack nor an overflow can shrink it under the cap.
        internal static string ItemClaimRefusal(Dto.TreasuryItemRequest req, int qtyCap, out int total)
        {
            total = 0;
            if (req.Payloads != null && req.Payloads.Count > 0)
            {
                if (req.Payloads.Count > MaxPayloadsPerDeposit) return $"That deposit carries too many stacks (limit {MaxPayloadsPerDeposit}).";
                long sum = 0;
                foreach (Items.KmhThingPayload p in req.Payloads)
                {
                    if (p == null || p.StackCount < 1 || !Util.KmhSafe.IsDefName(p.DefName)
                        || (!string.IsNullOrEmpty(p.StuffDefName) && !Util.KmhSafe.IsDefName(p.StuffDefName)))
                        return "That deposit carries an invalid stack.";
                    if (Items.KmhItemSafety.IsSilverDef(p.DefName)) return Items.KmhItemSafety.SilverAsItemRefusal;
                    if (p.DefName.Length > Util.KmhSafe.MaxDefLength || (p.ScribeXml ?? "").Length > MaxScribeChars || ExtrasTooLong(p))
                        return "That deposit carries a stack too large to store.";
                    if (!Items.KmhItemSafety.BlobMatches(p, out string blobWhy))
                        return $"That deposit's saved item does not match what it names - {blobWhy}.";
                    sum += p.StackCount;
                }
                if (sum > int.MaxValue || (qtyCap > 0 && sum > qtyCap))
                    return $"That item deposit is over the server's per-deposit limit ({qtyCap}).";
                total = (int)sum;
                return null;
            }
            if (string.IsNullOrEmpty(req.ItemDefName) || req.Qty <= 0) return "That deposit names no item.";
            if (!Util.KmhSafe.IsItemKey(req.ItemDefName)) return "That deposit names no item this server can store.";
            if (Items.KmhItemSafety.IsSilverDef(req.ItemDefName)) return Items.KmhItemSafety.SilverAsItemRefusal;
            if (qtyCap > 0 && req.Qty > qtyCap) return $"That item deposit is over the server's per-deposit limit ({qtyCap}).";
            // A complex item sent as a bare count would be minted with default state, so it is refused, never held.
            if (!Items.KmhItemSafety.IsCompactDepositSafe(req.ItemDefName.Split('|')[0], out string unsafeReason))
                return $"That item has to be deposited with its full state ({unsafeReason}).";
            total = req.Qty;
            return null;
        }

        private static void OnWithdrawItem(ServerClient client, KmhEnvelope env)
        {
            string username = client?.GetData<UserFile>()?.Username;
            Dto.TreasuryItemRequest req = env?.DataAs<Dto.TreasuryItemRequest>();
            if (req == null) return;
            if (!Gate(client, username, isWithdraw: true, isGuild: false, isItem: true, env)) return;
            // Extension veto, asked before the debit. A fingerprint names the item taken; item_def_name is only a label.
            string vetoDef = string.IsNullOrEmpty(req.Fingerprint) ? req.ItemDefName
                           : TreasuryStore.PayloadDefOf(username, req.Fingerprint) ?? req.ItemDefName;
            KMH.Sdk.Server.Hooks.KmhHookVerdict wv = Extensibility.KmhHooks.Instance.CheckTreasuryWithdraw(
                new KMH.Sdk.Server.Hooks.KmhTreasuryWithdrawContext(username, isItem: true, vetoDef, req.Qty, silverAmount: 0));
            if (wv.Denied) { KmhRouter.Notify(client, "negative", wv.Reason); return; }

            string overLimit = ItemWithdrawRefusal(req.Qty);
            if (overLimit != null) { KmhRouter.Notify(client, "negative", overLimit); SendSnapshotTo(client); return; }

            var op = new Security.KmhOpClaim("treasury.withdraw_item", username, env);
            if (!op.Begin()) { SendSnapshotTo(client); return; }

            // A single displayed row can deliver many physical stacks. Check the plan before the debit.
            if (!string.IsNullOrEmpty(req.Fingerprint))
            {
                int qty = req.Qty;
                if (qty <= 0) { op.Release(); SendSnapshotTo(client); return; }
                // The instances are only known once taken, so the id comes first and the vault keeps a pending take
                // until the row naming them is written - the same order a full-state listing uses.
                Transactions.KmhTransaction ptx = Transactions.KmhTransactionRepository.PrepareTake(
                    username, Transactions.KmhTxType.Withdrawal, "withdraw full-state item(s)", 0);
                bool tooLarge = false, rowShort = false;
                System.Collections.Generic.List<Items.KmhThingPayload> granted = ptx == null ? null
                    : TreasuryStore.WithdrawPayloadsForDelivery(username, req.Fingerprint, qty, ptx.TakeMarker,
                                                               ptx.RefundMarker, env.GetInt("stack_limit_hint"), out tooLarge, out rowShort);
                if (granted != null && granted.Count > 0)
                {
                    int taken = 0; foreach (var g in granted) taken += g.StackCount;
                    if (!Transactions.KmhTransactionRepository.CommitTake(ptx, granted))
                    {
                        TreasuryStore.ReturnPendingTake(username, ptx.TakeMarker, ptx.RefundMarker, granted,
                                                        "withdrawal could not be recorded");
                        KmhRouter.Notify(client, "negative", "The server couldn't record that withdrawal - your items stayed in the vault.");
                        SendSnapshotTo(client);
                        return;
                    }
                    if (!TreasuryStore.ClearPendingTake(username, ptx.TakeMarker))
                    {
                        // The row is written, so compensation returns the instances once, on its own refund marker.
                        Transactions.KmhTransactionRepository.Compensate(ptx);
                        SendSnapshotTo(client);
                        return;
                    }
                    ServerLog.Info($"Treasury: {username} withdrew x{taken} full-state item(s).");
                    Features.Economy.EconomyAccess.RecordAction(username, true);
                    Delivery.OutboundDelivery d = Delivery.DeliveryStore.OweForWithdrawal(ptx, 0, null, granted);
                    if (d != null) Delivery.DeliveryHandler.Send(client, d);
                    SendSnapshotTo(client);
                }
                else
                {
                    op.Release();
                    // Almost always a row the player drained a moment ago, so say that rather than implying a mismatch.
                    KmhRouter.Notify(client, "negative", tooLarge ? TreasuryStore.DeliveryTooLarge
                        : rowShort ? RowShort
                        : "Nothing left to withdraw from that row - your vault view has been refreshed.");
                    SendSnapshotTo(client);
                }
                return;
            }

            string itemDefName = req.ItemDefName ?? "";
            int    legacyQty   = req.Qty;
            if (string.IsNullOrEmpty(itemDefName) || legacyQty <= 0) { op.Release(); return; }
            var legs = new System.Collections.Generic.Dictionary<string, int> { { itemDefName, legacyQty } };
            Transactions.KmhTransaction itx = Transactions.KmhTransactionRepository.OpenWithdrawal(
                username, $"withdraw x{legacyQty} {itemDefName}", 0, legs);
            if (itx == null)
            {
                op.Release();
                KmhRouter.Notify(client, "negative", "The server couldn't record that withdrawal - nothing was taken.");
                SendSnapshotTo(client);
                return;
            }
            if (TreasuryStore.WithdrawItemForTxn(username, itemDefName, legacyQty, itx.TakeMarker, note: ""))
            {
                ServerLog.Info($"Treasury: {username} withdrew x{legacyQty} {itemDefName}");
                Features.Economy.EconomyAccess.RecordAction(username, true);
                Delivery.OutboundDelivery d = Delivery.DeliveryStore.OweForWithdrawal(itx, 0, legs, null);
                if (d != null) Delivery.DeliveryHandler.Send(client, d);
                SendSnapshotTo(client);
            }
            else
            {
                Transactions.KmhTransactionRepository.Abort(itx);
                op.Release();
                ServerLog.Verbose($"Treasury withdraw_item rejected (insufficient) for {username}");
                KmhRouter.Notify(client, "negative", "Item withdraw failed - not enough in the vault, or no permission.");
                SendSnapshotTo(client);
            }
        }

        // Destroys goods in the caller's own vault, so junk never has to be shipped home first. No delivery, no cooldown and
        // no quantity limit, but the same rules decide who may take from the vault at all.
        private static void OnDiscardItem(ServerClient client, KmhEnvelope env)
        {
            string username = client?.GetData<UserFile>()?.Username;
            Dto.TreasuryItemRequest req = env?.DataAs<Dto.TreasuryItemRequest>();
            if (req == null || string.IsNullOrEmpty(username) || req.Qty <= 0) return;
            if (!Gate(client, username, isWithdraw: true, isGuild: false, isItem: true, env)) return;
            bool stored = !string.IsNullOrEmpty(req.Fingerprint);
            string def = stored ? TreasuryStore.PayloadDefOf(username, req.Fingerprint) ?? "" : req.ItemDefName ?? "";
            KMH.Sdk.Server.Hooks.KmhHookVerdict wv = Extensibility.KmhHooks.Instance.CheckTreasuryWithdraw(
                new KMH.Sdk.Server.Hooks.KmhTreasuryWithdrawContext(username, isItem: true, def, req.Qty, silverAmount: 0));
            if (wv.Denied) { KmhRouter.Notify(client, "negative", wv.Reason); return; }

            var op = new Security.KmhOpClaim("treasury.discard_item", username, env);
            if (!op.Begin()) { SendSnapshotTo(client); return; }
            long gone = def.Length == 0 ? 0 : TreasuryStore.Discard(username, stored ? req.Fingerprint : null, def, req.Qty);
            if (gone > 0) ServerLog.Info($"Treasury: {username} discarded x{gone} {def}");
            else
            {
                op.Release();
                KmhRouter.Notify(client, "negative", "Nothing was discarded - your vault view has been refreshed.");
            }
            SendSnapshotTo(client);
        }

        // Bounded like a deposit (Treasury.MaxItemDepositQtyPerTx; 0 = no limit), so one request never owes an unbounded
        // delivery. Over the limit nothing is taken: a player who chose an amount gets exactly that or a refusal, never less.
        internal static int ItemWithdrawLimit()
        {
            int cap = Features.Economy.EconomyConfig.Current.Treasury.MaxItemDepositQtyPerTx;
            return cap > 0 ? cap : 0;
        }

        internal const string OverWithdrawLimit =
            "That withdrawal is over the server's per-withdrawal limit ({0}). Nothing was taken - choose a smaller quantity.";
        internal const string RowShort =
            "That row no longer holds the amount you chose - nothing was taken. Your vault view has been refreshed.";

        internal static string ItemWithdrawRefusal(int qty)
        {
            int cap = ItemWithdrawLimit();
            return cap > 0 && qty > cap ? string.Format(OverWithdrawLimit, cap) : null;
        }

        // The one "send this client its vault" every board handler uses after it moves value.
        internal static void SendSnapshotTo(ServerClient client)
        {
            string username = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(username)) return;

            TreasurySnapshot snapshot = TreasuryStore.GetSnapshotFor(username);
            KmhRouter.SendTo(client, KmhProtocol.Kind.TreasurySnapshot, snapshot);
        }

        // Found online first: the copy is made under the treasury lock, and an offline player's would go nowhere.
        internal static bool PushTo(string username)
        {
            ServerClient c = KmhRouter.ResolveClient(username);
            return c != null && KmhRouter.SendTo(c, KmhProtocol.Kind.TreasurySnapshot, TreasuryStore.GetSnapshotFor(username));
        }
    }
}
