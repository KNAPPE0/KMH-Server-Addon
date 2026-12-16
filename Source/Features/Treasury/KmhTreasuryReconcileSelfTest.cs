using System;
using System.Collections.Generic;

namespace KMHServerAddon.Features.Treasury
{
    // Reverting a deposit whose goods the client already removed destroys them, so that case is never reverted.
    internal static class KmhTreasuryReconcileSelfTest
    {
        // The bound must refuse new deposits rather than reap old ones, which would destroy already-removed goods.
        private static void PendingBacklog(List<(string, bool, string)> r)
        {
            string user = "kmh-selftest-backlog";
            int cap = Economy.EconomyConfig.Current.Treasury.MaxUnconfirmedPerPlayer;
            r.Add(("Pending: the backlog bound is configured and clamped sane", cap >= 1 && cap <= 1000, $"cap={cap}"));

            int before = TreasuryStore.UnconfirmedDepositCount(user);
            bool opened = TreasuryStore.BeginPendingDeposit(user, new Dto.PendingDeposit
                { TxnId = "kmh-selftest-backlog-1", Kind = Dto.PendingDeposit.KindSilver, Silver = 1 });
            int after = TreasuryStore.UnconfirmedDepositCount(user);
            r.Add(("Pending: an opened deposit is counted as unconfirmed", opened && after == before + 1, $"{before} -> {after}"));

            bool dupe = TreasuryStore.BeginPendingDeposit(user, new Dto.PendingDeposit
                { TxnId = "kmh-selftest-backlog-1", Kind = Dto.PendingDeposit.KindSilver, Silver = 1 });
            r.Add(("Pending: the same txn id never opens twice, so one action is one record",
                   !dupe && TreasuryStore.UnconfirmedDepositCount(user) == after, ""));

            // The generation at open is what later tells a stale pending apart from one whose goods a save removed.
            var probe = new Dto.PendingDeposit { TxnId = "kmh-selftest-backlog-2", Kind = Dto.PendingDeposit.KindSilver, Silver = 1 };
            TreasuryStore.BeginPendingDeposit(user, probe);
            r.Add(("Pending: a new record records the save generation it was opened at", probe.SaveGenAtOpen >= 0, $"gen={probe.SaveGenAtOpen}"));

            bool underCap = !TreasuryHandler.WouldRefuseForBacklogForTest(user, out _);
            r.Add(("Pending: a player under the cap is never refused", underCap, $"open={TreasuryStore.UnconfirmedDepositCount(user)} cap={cap}"));

            for (int i = TreasuryStore.UnconfirmedDepositCount(user); i < cap; i++)
                TreasuryStore.BeginPendingDeposit(user, new Dto.PendingDeposit
                    { TxnId = $"kmh-selftest-fill-{i}", Kind = Dto.PendingDeposit.KindSilver, Silver = 1 });

            int atCap = TreasuryStore.UnconfirmedDepositCount(user);
            bool refused = TreasuryHandler.WouldRefuseForBacklogForTest(user, out string why);
            r.Add(("Pending: at the cap a further deposit is refused", refused && atCap >= cap, $"open={atCap} cap={cap}"));
            r.Add(("Pending: the refusal names the backlog and what clears it",
                   refused && why != null && why.Contains("waiting for your game to save"), why ?? "(none)"));

            // The gate must sit in preflight, the approval asked before the client removes anything: driven through it.
            bool silverRefused = !TreasuryHandler.SilverPreflightForTest(user, 1, out string silverWhy);
            bool itemRefused = !TreasuryHandler.ItemPreflightForTest(user, "Steel", 1, false, out string itemWhy, out _);
            r.Add(("Pending: the backlog gate refuses at preflight, before any goods are removed",
                   silverRefused && itemRefused && silverWhy == why && itemWhy == why, $"silver='{silverWhy}' item='{itemWhy}'"));

            // Approved before the cap filled: the client has already taken the silver out, so it is booked, not refused.
            var session = new ServerClient(null, null, createListener: false);
            session.GetData<UserFile>(new UserFile { Username = user });
            string token = TreasuryHandler.IssuePreflightForTest(session, user, "silver", 5, "", 0);
            int openBefore = TreasuryStore.UnconfirmedDepositCount(user);
            TreasuryHandler.DepositSilverForTest(session, SubProtocol.KmhEnvelope.ParseForTest(new
                { amount = 5, txn_id = "kmh-selftest-approved-" + Guid.NewGuid().ToString("N").Substring(0, 8), deposit_token = token }));
            int openAfter = TreasuryStore.UnconfirmedDepositCount(user);
            TreasuryHandler.ReapPreflightForTest();
            r.Add(("Pending: a deposit approved before the cap filled is booked when it arrives at the cap",
                   !string.IsNullOrEmpty(token) && openAfter == openBefore + 1, $"open {openBefore} -> {openAfter}"));

            TreasuryStore.DiscardPendingForTest(user);
            r.Add(("Pending: the self-test leaves no records behind", TreasuryStore.UnconfirmedDepositCount(user) == 0, ""));
        }

        // Without ledger scope a reload keeps a fresh deposit it lost and undoes deposits from another colony.
        private static void LedgerScopedRollback(List<(string, bool, string)> r)
        {
            string L = "a1b2c3d4e5f60718293a4b5c6d7e8f90", M = "0f1e2d3c4b5a69788796a5b4c3d2e1f0";
            var have = new HashSet<string>(StringComparer.Ordinal) { "C" };
            var unsaved = new HashSet<string>(StringComparer.Ordinal) { "U" };
            r.Add(("Rollback undo (ledger): that colony's commit after the loaded save is undone, with no time grace",
                   TreasuryStore.ShouldUndoInLedger("X", L, 2, L, 1, have, unsaved), ""));
            r.Add(("Rollback undo (ledger): another colony's commit is LEFT ALONE",
                   !TreasuryStore.ShouldUndoInLedger("X", M, 9, L, 1, have, unsaved), ""));
            r.Add(("Rollback undo (ledger): a commit at or before the loaded generation is LEFT ALONE",
                   !TreasuryStore.ShouldUndoInLedger("X", L, 1, L, 1, have, unsaved), ""));
            r.Add(("Rollback undo (ledger): a commit the save still lists, or unsaved goods, is LEFT ALONE",
                   !TreasuryStore.ShouldUndoInLedger("C", L, 2, L, 1, have, unsaved) && !TreasuryStore.ShouldUndoInLedger("U", L, 2, L, 1, have, unsaved), ""));
            r.Add(("Rollback undo (ledger): no ledger or no txn id never acts",
                   !TreasuryStore.ShouldUndoInLedger("X", "", 2, "", 1, have, unsaved) && !TreasuryStore.ShouldUndoInLedger("", L, 2, L, 1, have, unsaved), ""));
            r.Add(("Ledger id: only the client's 32-hex form is taken",
                   TreasuryStore.LedgerIdOrEmpty(L) == L && TreasuryStore.LedgerIdOrEmpty(null) == "" && TreasuryStore.LedgerIdOrEmpty(L.ToUpperInvariant()) == ""
                   && TreasuryStore.LedgerIdOrEmpty(L + "0") == "" && TreasuryStore.LedgerIdOrEmpty("g" + L.Substring(1)) == "", ""));

            string who = "kmh-selftest-ledger-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            try
            {
                bool Deposit(string txn, int silver, string ledger, long gen)
                    => TreasuryStore.BeginPendingDeposit(who, new Dto.PendingDeposit { TxnId = txn, Kind = Dto.PendingDeposit.KindSilver, Silver = silver })
                       && TreasuryStore.ConfirmDeposits(who, new[] { txn }, ledger, gen) == 1;
                string elsewhere = Guid.NewGuid().ToString("N"), older = Guid.NewGuid().ToString("N"), fresh = Guid.NewGuid().ToString("N");
                bool made = Deposit(elsewhere, 40, M, 1) && Deposit(older, 7, L, 1) && Deposit(fresh, 99, L, 2);
                TreasuryStore.NoteSaveGeneration(who, 1, M);
                TreasuryStore.NoteSaveGeneration(who, 2, L);
                long seen = TreasuryStore.NoteSaveGeneration(who, 1, L);
                (int undone, int flagged) = TreasuryStore.ReverseRolledBackCommits(who, new[] { older }, null, 120, L, 1);
                long silver = TreasuryStore.GetPersonalSilver(who);
                r.Add(("Rollback undo (ledger): a reload undoes only that colony's later deposit, however fresh, and nothing elsewhere",
                       made && TreasuryStore.SaveGenerationWentBackwards(seen, 1) && undone == 1 && flagged == 0 && silver == 47,
                       $"made={made} seen={seen} undone={undone} silver={silver} (want 47)"));
                r.Add(("Rollback undo (ledger): a colony never seen before is no rollback",
                       TreasuryStore.NoteSaveGeneration(who, 1, "ffffffffffffffffffffffffffffffff") == 0, ""));
                r.Add(("Rollback undo (ledger): a colony-scoped report leaves the player-wide watermark alone",
                       TreasuryStore.LastSaveGenerationOf(who) == 0, $"player-wide={TreasuryStore.LastSaveGenerationOf(who)}"));
                for (int i = 0; i < TreasuryStore.MaxLedgersPerVault + 8; i++) TreasuryStore.NoteSaveGeneration(who, 100 + i, Guid.NewGuid().ToString("N"));
                r.Add(("Rollback undo (ledger): colonies tracked per player are bounded",
                       TreasuryStore.LedgerCountForTest(who) == TreasuryStore.MaxLedgersPerVault, $"{TreasuryStore.LedgerCountForTest(who)}"));
            }
            finally { TreasuryStore.PurgeOwnerForTest(who); }

            // I-126 end to end: colony M's connection stamps its deposit; colony L's reconcile leaves it, M's own reverts it.
            string twoColonies = "kmh-selftest-ledger2-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var hadOutL = SubProtocol.KmhRouter.OutboundForTest;
            try
            {
                SubProtocol.KmhRouter.OutboundForTest = (cl, kind, data) => { };
                var mConn = new ServerClient(null, null, createListener: false);
                mConn.GetData<UserFile>(new UserFile { Username = twoColonies });
                TreasuryHandler.ConfirmForTest(mConn, SubProtocol.KmhEnvelope.ParseForTest(new { txn_ids = new string[0], epoch = 0, ledger = M }));
                string stamp = TreasuryHandler.ConnectionLedger(mConn);
                string txn = Guid.NewGuid().ToString("N");
                bool opened = TreasuryStore.BeginPendingDeposit(twoColonies, new Dto.PendingDeposit
                    { TxnId = txn, Kind = Dto.PendingDeposit.KindSilver, Silver = 5, OpenedLedger = stamp });
                System.Threading.Thread.Sleep(30);
                var (_, byOther) = TreasuryStore.ReconcileDeposits(twoColonies, null, null, 0, L, 0);
                var (_, byOwn) = TreasuryStore.ReconcileDeposits(twoColonies, null, null, 0, M, 0);
                r.Add(("Reconcile: a connection's colony stamps its deposit; another colony's reconcile leaves it, its own reverts it",
                       opened && stamp == M && byOther == 0 && byOwn == 1, $"stamped={stamp == M} opened={opened} reverted by other={byOther} by own={byOwn}"));
            }
            finally { SubProtocol.KmhRouter.OutboundForTest = hadOutL; TreasuryStore.PurgeOwnerForTest(twoColonies); }

            // A colony argument the handler drops silently falls back to the player-wide rule.
            string src = Maintenance.KmhSourceProbe.Read(System.IO.Path.Combine("Features", "Treasury", "TreasuryHandler.cs"));
            if (src == null)
                r.Add(Diagnostics.KmhSelfTestResult.Skipped("Rollback undo (ledger): the handler passes the colony to every step", "no source tree beside this build"));
            else
                r.Add(("Rollback undo (ledger): the handler passes the colony to every step",
                       src.Contains("ConfirmDeposits(username, ids, LedgerOf(env)") && src.Contains("ReconcileDeposits(username, ids, unsaved, ReconcileGraceSeconds, ledger, gen)")
                       && src.Contains("ReverseRolledBackCommits(username, ids, unsaved, ReconcileGraceSeconds, ledger, gen)")
                       && src.Contains("TreasuryStore.NoteSaveGeneration(username, gen, ledger)"), ""));
        }

        // Reversal after a player reloads: a merged deposit is held for an admin, never kept twice; a borrowed
        // fingerprint never takes a different item; a crash or a retry moves the value once.
        private static void UncertainReversal(List<(string, bool, string)> r)
        {
            Items.KmhThingPayload Rice(string fp, int count, int hp) => new Items.KmhThingPayload
            {
                DefName = "RawRice", StackCount = count, HitPoints = hp, MaxHitPoints = 60, Mergeable = true,
                ScribeXml = $"<thing><def>RawRice</def><health>{hp}</health></thing>", Fingerprint = fp,
            };
            Items.KmhThingPayload Gear(string def, string stuff, int quality, string fp) => new Items.KmhThingPayload
            {
                DefName = def, StuffDefName = stuff, Quality = quality, StackCount = 1, HitPoints = 100, MaxHitPoints = 100,
                ScribeXml = $"<thing><def>{def}</def></thing>", Fingerprint = fp,
            };
            bool Deposit(string who, string txn, Items.KmhThingPayload p)
                => TreasuryStore.BeginPendingDeposit(who, new Dto.PendingDeposit { TxnId = txn, Kind = Dto.PendingDeposit.KindPayload, Payloads = new List<Items.KmhThingPayload> { p } })
                   && TreasuryStore.ConfirmDeposits(who, new[] { txn }) == 1;
            int Units(string who, string def)
            {
                int n = 0;
                foreach (Items.KmhThingPayload p in TreasuryStore.StoredPayloadsForTest(who) ?? new List<Items.KmhThingPayload>())
                    if (p.DefName == def) n += p.StackCount;
                return n;
            }
            int Held(string who)
            {
                int n = 0;
                foreach (Recovery.Dto.RecoveryRecord h in Recovery.RecoveryStore.ForUser(who)) if (h.Kind == "item" && h.Payload != null) n += h.Payload.StackCount;
                return n;
            }
            string Who() => "kmh-selftest-rev-" + Guid.NewGuid().ToString("N").Substring(0, 8);

            {
                string who = Who(), first = Guid.NewGuid().ToString("N"), merged = Guid.NewGuid().ToString("N");
                try
                {
                    bool made = Deposit(who, first, Rice("fpA", 100, 60)) && Deposit(who, merged, Rice("fpB", 50, 50));
                    bool oneStack = (TreasuryStore.StoredPayloadsForTest(who)?.Count ?? 0) == 1;
                    (int undone, _) = TreasuryStore.ReverseRolledBackCommits(who, new[] { first }, null, 0);
                    int vault = Units(who, "RawRice"), held = Held(who);
                    (int again, _) = TreasuryStore.ReverseRolledBackCommits(who, new[] { first }, null, 0);
                    bool once = again == 0 && Units(who, "RawRice") == 100 && Held(who) == 50;
                    r.Add(("Reversal: a deposit that merged into a stack is taken out into a hold for an admin, not kept twice, and only once",
                           made && oneStack && undone == 1 && vault == 100 && held == 50 && once,
                           $"made={made} merged={oneStack} undone={undone} vault={vault} (want 100) held={held} (want 50) retry moves nothing={once}"));
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); Recovery.RecoveryStore.ClearUser(who); }
            }

            {
                string who = Who(), cheap = Guid.NewGuid().ToString("N"), dear = Guid.NewGuid().ToString("N");
                try
                {
                    // A modified client deposits a sword under the fingerprint of a knife it deposited earlier.
                    bool made = Deposit(who, cheap, Gear("MeleeWeapon_Knife", "Steel", 2, "fpJ"))
                             && Deposit(who, dear, Gear("MeleeWeapon_LongSword", "Plasteel", 5, "fpJ"));
                    TreasuryStore.ReverseRolledBackCommits(who, new[] { cheap }, null, 0);
                    bool knife = Units(who, "MeleeWeapon_Knife") == 1, sword = Units(who, "MeleeWeapon_LongSword") == 0;
                    r.Add(("Reversal: a borrowed fingerprint takes back the item deposited, never the one it borrowed from",
                           made && knife && sword, $"made={made} knife kept={knife} sword taken={sword}"));
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); Recovery.RecoveryStore.ClearUser(who); }
            }

            {
                string who = Who(), only = Guid.NewGuid().ToString("N");
                try
                {
                    bool made = Deposit(who, only, Gear("MeleeWeapon_LongSword", "Plasteel", 5, "fpS"));
                    (int undone, _) = TreasuryStore.ReverseRolledBackCommits(who, new string[0], null, 0);
                    bool exact = undone == 1 && Units(who, "MeleeWeapon_LongSword") == 0 && Held(who) == 0;
                    r.Add(("Reversal: an unmerged deposit is still taken back exactly, with no hold", made && exact, $"made={made} exact={exact}"));
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); Recovery.RecoveryStore.ClearUser(who); }
            }

            {
                string who = Who(), first = Guid.NewGuid().ToString("N"), merged = Guid.NewGuid().ToString("N");
                try
                {
                    bool made = Deposit(who, first, Rice("fpA", 100, 60)) && Deposit(who, merged, Rice("fpB", 50, 50));
                    // The hold lands, the vault write does not, and the process dies: both stores come back from disk.
                    using (Persistence.JsonFileStore.FailWritesForTest(p => Persistence.KmhDataPaths.IsTreasuryStorePath(p) ? "selftest: disk full" : null))
                        TreasuryStore.ReverseRolledBackCommits(who, new[] { first }, null, 0);
                    TreasuryStore.LoadFromDisk();
                    TreasuryStore.ReverseRolledBackCommits(who, new[] { first }, null, 0);
                    int vault = Units(who, "RawRice"), held = Held(who), holds = Recovery.RecoveryStore.ForUser(who).Count;
                    r.Add(("Reversal: a crash between the hold and the vault write ends with one hold and the vault reduced once",
                           made && vault == 100 && held == 50 && holds == 1, $"made={made} vault={vault} (want 100) held={held} in {holds} hold(s)"));
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); Recovery.RecoveryStore.ClearUser(who); }
            }

            {
                string who = Who(), first = Guid.NewGuid().ToString("N"), merged = Guid.NewGuid().ToString("N");
                try
                {
                    bool made = Deposit(who, first, Rice("fpA", 100, 60)) && Deposit(who, merged, Rice("fpB", 50, 50));
                    using (Persistence.JsonFileStore.FailWritesForTest(p => p == Persistence.KmhDataPaths.RecoveryFile ? "selftest: disk full" : null))
                        TreasuryStore.ReverseRolledBackCommits(who, new[] { first }, null, 0);
                    int vault = Units(who, "RawRice"), holds = Recovery.RecoveryStore.ForUser(who).Count;
                    r.Add(("Reversal: when the hold cannot be written, nothing is taken against it",
                           made && vault == 150 && holds == 0, $"made={made} vault={vault} (want 150 untouched) holds={holds}"));
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); Recovery.RecoveryStore.ClearUser(who); }
            }
        }

        // The save-generation mark must survive a restart without costing a write per report; LoadFromDisk is the crash.
        private static void SaveGenerationOnDisk(List<(string, bool, string)> r)
        {
            const string L = "c0ffee00c0ffee00c0ffee00c0ffee00";
            string who = "kmh-selftest-savegen-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string fresh = "kmh-selftest-savegen-new-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var hadOut = SubProtocol.KmhRouter.OutboundForTest;
            int writes = 0;
            ServerClient Link(string user) { var c = new ServerClient(null, null, createListener: false); c.GetData<UserFile>(new UserFile { Username = user }); return c; }
            int Writes(Action report)
            {
                writes = 0;
                using (Persistence.JsonFileStore.FailWritesForTest(p => { if (Persistence.KmhDataPaths.IsTreasuryStorePath(p)) writes++; return null; }))
                    report();
                return writes;
            }
            void Reconnect(string user, long epoch, params string[] saved)
                => TreasuryHandler.ReconcileForTest(Link(user), SubProtocol.KmhEnvelope.ParseForTest(new { committed = saved, pending = new string[0], epoch, ledger = L }));
            void Confirm(string user, long epoch, string txn)
                => TreasuryHandler.ConfirmForTest(Link(user), SubProtocol.KmhEnvelope.ParseForTest(new { txn_ids = new[] { txn }, epoch, ledger = L }));
            long Mark() => TreasuryStore.LedgerGenerationForTest(who, L);
            try
            {
                SubProtocol.KmhRouter.OutboundForTest = (cl, kind, data) => { };
                string a = Guid.NewGuid().ToString("N");
                bool made = TreasuryStore.BeginPendingDeposit(who, new Dto.PendingDeposit { TxnId = a, Kind = Dto.PendingDeposit.KindSilver, Silver = 10 });

                int confirmWrites = Writes(() => Confirm(who, 2, a));
                TreasuryStore.LoadFromDisk();
                r.Add(("Save generation: a confirm's commit carries the mark in its one vault write, and a crash keeps both",
                       made && confirmWrites == 1 && Mark() == 2 && TreasuryStore.GetPersonalSilver(who) == 10,
                       $"made={made} writes={confirmWrites} (want 1) mark={Mark()} (want 2) silver={TreasuryStore.GetPersonalSilver(who)}"));

                int reconnectWrites = Writes(() => Reconnect(who, 5, a));
                int leftForCheck = TreasuryStore.CheckPersisted();
                TreasuryStore.LoadFromDisk();
                r.Add(("Save generation: a reconnect that commits nothing still puts its newer mark on disk, so a crash keeps it",
                       reconnectWrites == 1 && Mark() == 5, $"writes={reconnectWrites} (want 1) mark after restart={Mark()} (want 5)"));
                r.Add(("Save generation: after a reconnect the periodic check finds nothing left in memory only",
                       leftForCheck == 0, $"check wrote {leftForCheck}"));

                int resendWrites = Writes(() => Confirm(who, 6, a));
                TreasuryStore.LoadFromDisk();
                r.Add(("Save generation: a confirm resent for a deposit already committed still saves its newer mark",
                       resendWrites == 1 && Mark() == 6, $"writes={resendWrites} mark={Mark()} (want 6)"));

                int sameWrites = Writes(() => Reconnect(who, 6, a));
                r.Add(("Save generation: the same report again writes nothing", sameWrites == 0, $"writes={sameWrites}"));

                Reconnect(who, 4, a);
                r.Add(("Save generation: after a restart an older save is still recognised and the mark is not lowered",
                       Mark() == 6 && TreasuryStore.GetPersonalSilver(who) == 10, $"mark={Mark()} (want 6) silver={TreasuryStore.GetPersonalSilver(who)}"));

                using (Persistence.JsonFileStore.FailWritesForTest(p => Persistence.KmhDataPaths.IsTreasuryStorePath(p) ? "selftest: disk full" : null))
                    Reconnect(who, 9, a);
                long heldInMemory = Mark();
                int checkWrote = TreasuryStore.CheckPersisted();
                TreasuryStore.LoadFromDisk();
                r.Add(("Save generation: a mark whose write failed stays owed and the periodic check saves it",
                       heldInMemory == 9 && checkWrote == 1 && Mark() == 9, $"memory={heldInMemory} check wrote={checkWrote} after restart={Mark()} (want 9)"));

                TreasuryStore.NoteSaveGeneration(who, 12, L);
                TreasuryStore.LoadFromDisk();
                long lost = Mark();
                Reconnect(who, 12, a);
                TreasuryStore.LoadFromDisk();
                r.Add(("Save generation: a crash before the write loses only that report, and the next connection restores it",
                       lost == 9 && Mark() == 12 && TreasuryStore.GetPersonalSilver(who) == 10, $"after crash={lost} (want 9) after reconnect={Mark()} (want 12)"));

                Reconnect(who, 1);
                r.Add(("Save generation: a save from before the deposit, loaded after the restarts, undoes it once",
                       TreasuryStore.GetPersonalSilver(who) == 0 && Mark() == 12, $"silver={TreasuryStore.GetPersonalSilver(who)} (want 0) mark={Mark()}"));

                int newcomerWrites = Writes(() => { Reconnect(fresh, 3); Confirm(fresh, 3, Guid.NewGuid().ToString("N")); });
                r.Add(("Save generation: a player with no treasury who reconnects or confirms gets none, in memory or on disk",
                       !TreasuryStore.HasVaultForUser(fresh) && newcomerWrites == 0, $"vault={TreasuryStore.HasVaultForUser(fresh)} writes={newcomerWrites}"));
            }
            finally
            {
                SubProtocol.KmhRouter.OutboundForTest = hadOut;
                TreasuryStore.PurgeOwnerForTest(who);
                TreasuryStore.PurgeOwnerForTest(fresh);
                TreasuryStore.SaveToDisk();
            }
        }

        private static void SavedStackRows(List<(string, bool, string)> r)
        {
            // A full stack has map fields. The last piece split off the source stack has none.
            Items.KmhThingPayload Food(string def, int count, int hp, long rot, string extra = "")
            {
                string id = def + count;
                var p = new Items.KmhThingPayload
                {
                    DefName = def, DisplayLabel = def, StackCount = count, Mergeable = true, Splittable = true,
                    Fidelity = Items.KmhThingPayload.FidelityFull, HitPoints = hp, MaxHitPoints = 60, RotProgressTicks = rot,
                    ScribeXml = $"<kmhthing><t Class=\"ThingWithComps\"><def>{def}</def><id>{id}</id>"
                        + (count == 50 ? "" : "\n  <map>0</map>\n  <pos>(2, 0, 1)</pos>\n  <spawnedTick>87</spawnedTick>\n")
                        + $"<health>{hp}</health><stackCount>{count}</stackCount><questTags IsNull=\"True\" />"
                        + $"<despawnedTick>-1</despawnedTick><rotProg>{rot}</rotProg>{extra}</t></kmhthing>"
                };
                p.Fingerprint = Items.KmhItemSafety.GetStateFingerprint(p);
                return p;
            }

            string who = "kmh-selftest-food-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            try
            {
                var unknownWear = TreasuryStore.GroupForDisplay(new List<Items.KmhThingPayload>
                    { Food("RawRice", 2250, 53, 60000), Food("RawRice", 50, 20, 45000), Food("RawRice", 50, -1, 30000) });
                // Known 2250@53 and 50@20 average to 52; counting the unknown stack as -1 would show 51.
                r.Add(("Food: a stack of unknown condition does not lower the condition an older client is shown",
                    unknownWear.Count == 1 && unknownWear[0].StackCount == 2350 && unknownWear[0].HitPoints == 52,
                    $"rows={unknownWear.Count} hp={unknownWear.FirstOrDefault()?.HitPoints}"));
                var rice = Food("RawRice", 2250, 53, 60000);
                var piece = Food("RawRice", 50, 8, 30000);
                var flour = Food("Flour", 1650, 52, 42000);
                var flourPiece = Food("Flour", 50, 52, 36000);
                var old = new List<Items.KmhThingPayload> { rice, piece, flour, flourPiece };
                var xml = old.Select(p => p.ScribeXml).ToArray();
                TreasuryStore.SeedSavedForTest(who, old, pending: false);
                TreasuryStore.CompactFungiblePayloads();
                var snap = TreasuryStore.GetSnapshotFor(who);
                var row = snap.ItemPayloads.FirstOrDefault(p => p.DefName == "RawRice");
                r.Add(("Food: existing 2250+50 rice and 1650+50 flour display two rows with original wear and freshness",
                    snap.ItemPayloads.Count == 2 && row?.StackCount == 2300 && row.Fingerprint == rice.Fingerprint
                    && row.Facts?.HpMin == 8 && row.Facts.HpMax == 53 && row.Facts.RotMin == 30000 && row.Facts.RotMax == 60000
                    && snap.ItemPayloads.Any(p => p.DefName == "Flour" && p.StackCount == 1700
                        && p.Facts?.RotMin == 36000 && p.Facts.RotMax == 42000)
                    && TreasuryStore.StoredPayloadsForTest(who).Select(p => p.ScribeXml).SequenceEqual(xml),
                    $"rows={snap.ItemPayloads.Count} rice={row?.StackCount}"));
                var granted = TreasuryStore.WithdrawPayloads(who, row?.Fingerprint, 2251);
                var left = TreasuryStore.StoredPayloadsForTest(who);
                r.Add(("Food: take across rice stacks preserves each batch and leaves flour alone",
                    granted?.Count == 2 && granted[0].StackCount == 2250 && granted[0].HitPoints == 53
                    && granted[1].StackCount == 1 && granted[1].HitPoints == 8 && granted[1].RotProgressTicks == 30000
                    && granted[1].ScribeXml == xml[1] && left.Count == 3 && left[0].StackCount == 49
                    && left[0].Fingerprint == piece.Fingerprint && left[0].HitPoints == 8 && left[0].ScribeXml == xml[1]
                    && left.Where(p => p.DefName == "Flour").Sum(p => p.StackCount) == 1700, $"remaining={left.Count}"));
                int added = TreasuryStore.DepositPayloads(who, new() { Food("RawRice", 2250, 53, 60000), Food("RawRice", 50, 8, 30000) });
                var log = TreasuryStore.GetSnapshotFor(who).RecentTransactions;
                r.Add(("Food: a batch logs incoming units once even if the saved stack grows during insertion",
                    added == 2300 && log.Count == 2 && log[0].Amount == 2251 && log[1].Amount == 2300
                    && log[1].ItemDefName.StartsWith("2300x "), $"added={added} log={log.Count}"));
            }
            finally { TreasuryStore.PurgeOwnerForTest(who); }

            string txn = Guid.NewGuid().ToString("N");
            who = "kmh-selftest-fold-" + txn.Substring(0, 8);
            try
            {
                var lots = new List<Items.KmhThingPayload> { Food("RawRice", 2250, 53, 60000), Food("RawRice", 50, 8, 30000) };
                bool done = TreasuryStore.BeginPendingDeposit(who, new Dto.PendingDeposit
                    { TxnId = txn, Kind = Dto.PendingDeposit.KindPayload, ItemDefName = "RawRice", Qty = 2300, Payloads = lots })
                    && TreasuryStore.ConfirmDeposits(who, new[] { txn }) == 1;
                // A later deposit is unrelated to the reversal, even when folded into the same stack.
                int extra = TreasuryStore.DepositPayloads(who, new() { Food("RawRice", 75, 53, 60000) });
                (int current, _) = TreasuryStore.ReverseRolledBackCommits(who, new[] { txn }, null, 0);
                (int undone, _) = TreasuryStore.ReverseRolledBackCommits(who, Array.Empty<string>(), null, 0);
                var remaining = TreasuryStore.StoredPayloadsForTest(who).Sum(p => p.StackCount);
                r.Add(("Food: rollback of 2250+50 cannot debit the final 50 twice from a later deposit",
                    done && extra == 75 && lots[0].StackCount == 2250 && lots[1].StackCount == 50
                    && current == 0 && undone == 1 && remaining == 75, $"current={current} undone={undone} remaining={remaining}"));
            }
            finally { TreasuryStore.PurgeOwnerForTest(who); Recovery.RecoveryStore.ClearUser(who); }

            var distinct = new[] { "<mod><id>A</id></mod>", "<mod><id>B</id></mod>",
                "<mod><health>8</health></mod>", "<mod><health>53</health></mod>",
                "<ingredients><li>Meat_Human</li></ingredients>", "<ingredients><li>RawCorn</li></ingredients>" }
                .Select(x => Food("Flour", 50, 52, 36000, x)).ToList();
            r.Add(("Food: ingredients and nested IDs or health prevent both display grouping and physical merging",
                TreasuryStore.GroupForDisplay(distinct).Count == distinct.Count
                && !Items.KmhItemSafety.CanMergeFungible(distinct[0], distinct[1])
                && !Items.KmhItemSafety.CanMergeFungible(distinct[2], distinct[3]), ""));
            var saved = Food("RawRice", 50, 53, 60000);
            var other = Food("RawRice", 75, 53, 60000);
            other.MaxHitPoints = 80;
            bool blocked = !Items.KmhItemSafety.CanMergeFungible(saved, other);
            other.MaxHitPoints = 60;
            other.StackCount = int.MaxValue;
            r.Add(("Food: preserve incompatible durability scales and refuse an overflowing physical fold",
                blocked && !Items.KmhItemSafety.CanMergeFungible(saved, other), ""));
        }

        private static void WoodStacks(List<(string, bool, string)> r)
        {
            Items.KmhThingPayload Wood(int id, int count = 75, int hp = 150, string extra = "") => new()
            {
                DefName = "WoodLog", DisplayLabel = "Wood", StackCount = count, Splittable = count > 1,
                HitPoints = hp, MaxHitPoints = 150, Fidelity = Items.KmhThingPayload.FidelityFull,
                ScribeXml = $"<kmhthing><t Class=\"ThingWithComps\"><def>WoodLog</def><id>WoodLog{id}</id>"
                    + (count == 1 ? "" : $"<map>0</map><pos>({id}, 0, 9)</pos><spawnedTick>{id}</spawnedTick>")
                    + $"<health>{hp}</health><stackCount>{count}</stackCount>{extra}"
                    + "<verbTracker><verbs IsNull=\"True\" /></verbTracker></t></kmhthing>"
            };
            string who = "kmh-selftest-wood-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            foreach (string def in new[] { "Beer", "ElephantTusk", "ThrumboHorn", "MastodonTusk", "AlphaThrumboHorn" })
            {
                int cap = def == "Beer" ? 25 : 10;
                var lots = new List<Items.KmhThingPayload> { Wood(1, cap), Wood(2, 1), Wood(3, cap, extra: "<styleDef>Carved</styleDef>") };
                foreach (var p in lots) { p.DefName = def; p.ScribeXml = p.ScribeXml.Replace("WoodLog", def); }
                var grouped = TreasuryStore.GroupForDisplay(lots);
                r.Add(($"Saved stacks: {def} includes a singleton and keeps styles separate",
                    grouped.Count == 2 && grouped[0].StackCount == cap + 1, $"rows={grouped.Count}"));
            }
            r.Add(("Board: a saved listing drops the stale first-stack quantity, keeping its condition",
                Items.KmhItemSafety.ListingNote(new() { Wood(1), Wood(2) }, "75x Wood") == ""
                && Items.KmhItemSafety.ListingNote(new() { Wood(3, 25, 120) }, "75x Wood") == "120/150hp", ""));
            try
            {
                var stacks = Enumerable.Range(1, 5).Select(i => Wood(i)).ToList();
                string txn = Guid.NewGuid().ToString("N");
                bool once = TreasuryStore.BeginPendingDeposit(who, new Dto.PendingDeposit
                    { TxnId = txn, Kind = Dto.PendingDeposit.KindPayload, Payloads = stacks })
                    && TreasuryStore.ConfirmDeposits(who, new[] { txn }) == 1
                    && TreasuryStore.ConfirmDeposits(who, new[] { txn }) == 0;
                var stored = TreasuryStore.StoredPayloadsForTest(who);
                var snap = TreasuryStore.GetSnapshotFor(who);
                var row = snap.ItemPayloads.FirstOrDefault();
                r.Add(("Wood: five saved stacks share one 375-unit row and deposit entry, even after a retry",
                    once && stored.Count == 5 && stored.Select(p => p.Fingerprint).Distinct().Count() == 5
                    && stored.All(p => p.StackCount == 75)
                    && stored.Select(p => p.ScribeXml).SequenceEqual(Enumerable.Range(1, 5).Select(i => Wood(i).ScribeXml))
                    && snap.ItemPayloads.Count == 1 && row.StackCount == 375 && string.IsNullOrEmpty(row.ScribeXml)
                    && snap.RecentTransactions.Count == 1 && snap.RecentTransactions[0].Amount == 375
                    && snap.RecentTransactions[0].ItemDefName == "375x Wood",
                    $"stored={stored.Count} rows={snap.ItemPayloads.Count} activity={snap.RecentTransactions.Count}"));

                var take = TreasuryStore.WithdrawPayloads(who, row?.Fingerprint, 76);
                snap = TreasuryStore.GetSnapshotFor(who);
                var last = snap.RecentTransactions.LastOrDefault();
                r.Add(("Wood: withdrawing 76 takes 75 and 1, logs 76 and leaves 299",
                    take?.Count == 2 && take[0].StackCount == 75 && take[1].StackCount == 1
                    && snap.ItemPayloads.Count == 1 && snap.ItemPayloads[0].StackCount == 299
                    && last?.Amount == 76 && last.ItemDefName == "76x Wood", last?.ItemDefName));

                int added = TreasuryStore.DepositPayloads(who, new() { Wood(6), Wood(7, 1) });
                snap = TreasuryStore.GetSnapshotFor(who);
                r.Add(("Wood: a separate direct deposit includes a singleton and logs only its own units",
                    added == 76 && snap.ItemPayloads.Count == 1 && snap.ItemPayloads[0].StackCount == 375
                    && snap.RecentTransactions.Count == 3 && snap.RecentTransactions[2].ItemDefName == "76x Wood",
                    $"added={added} activity={snap.RecentTransactions.Count}"));

                var rows = TreasuryStore.GroupForDisplay(new() { Wood(1), Wood(2), Wood(3, hp: 120),
                    Wood(4, extra: "<questTags><li>quest</li></questTags>"),
                    Wood(5, extra: "<mod><id>A</id></mod>"), Wood(6, extra: "<mod><id>B</id></mod>") });
                r.Add(("Wood: wear, quest tags and nested mod IDs stay separate",
                    rows.Count == 5 && rows[0].StackCount == 150, $"rows={rows.Count}"));

                TreasuryStore.DepositPayloads(who, new() { Wood(8, hp: 120), Wood(9, hp: 100) });
                var clean = TreasuryStore.WithdrawPayloads(who, snap.ItemPayloads.FirstOrDefault()?.Fingerprint, 400);
                var remaining = TreasuryStore.GetSnapshotFor(who);
                r.Add(("Wood: an oversized take stops before damaged stacks and preserves their separate entries",
                    clean?.Sum(p => p.StackCount) == 375 && clean.All(p => p.HitPoints == 150 && p.StackCount <= 75)
                    && remaining.ItemPayloads.Count == 2 && remaining.RecentTransactions.Count == 6
                    && remaining.RecentTransactions.Last().ItemDefName == "375x Wood",
                    $"remaining rows={remaining.ItemPayloads.Count}"));
                TreasuryStore.TryWithdrawMatchingPayloads(who, "WoodLog", "", 0, false, true, 100, "");
                last = TreasuryStore.GetSnapshotFor(who).RecentTransactions.LastOrDefault();
                r.Add(("Wood: a filtered take across conditions reports the full count without claiming one condition",
                    last?.Amount == 100 && last.ItemDefName == "100x WoodLog (mixed)", last?.ItemDefName));
            }
            finally { TreasuryStore.PurgeOwnerForTest(who); }
        }

        private static void WholeLotChoices(List<(string, bool, string)> r)
        {
            Items.KmhThingPayload Lot(int id, int count = 5, bool split = false, int ticks = 12) => new()
            {
                DefName = "Wastepack", StackCount = count, Splittable = split, Fidelity = Items.KmhThingPayload.FidelityFull,
                ScribeXml = $"<kmhthing><t><def>Wastepack</def><id>Wastepack{id}</id><stackCount>{count}</stackCount><dissolveTicks>{ticks}</dissolveTicks></t></kmhthing>"
            };
            var rows = TreasuryStore.GroupForDisplay(new() { Lot(1), Lot(2) });
            var facts = rows.FirstOrDefault()?.Facts;
            string wire = Newtonsoft.Json.JsonConvert.SerializeObject(facts);
            var old = Newtonsoft.Json.JsonConvert.DeserializeObject<Items.KmhItemFacts>("{}");
            r.Add(("Whole lots: a row of two indivisible fives offers 5 or 10, without inventing health or freshness",
                rows.Count == 1 && rows[0].StackCount == 10 && facts?.QtyStep == 5 && facts.RotMin == -1
                && facts.RotMax == -1 && facts.HpMin == -1 && facts.HpMax == -1
                && (int?)Newtonsoft.Json.Linq.JObject.Parse(wire)["qty_step"] == 5 && old.QtyStep == 1
                && !Newtonsoft.Json.JsonConvert.SerializeObject(old).Contains("qty_step"), wire));
            int Step(params Items.KmhThingPayload[] stacks) => Items.KmhItemFacts.QuantityStep(stacks);
            r.Add(("Whole lots: mixed sizes, different states, single units and splittable goods impose no common step",
                Step(Lot(1), Lot(2, 3)) == 1 && TreasuryStore.GroupForDisplay(new() { Lot(1), Lot(2, ticks: 99) }).Count == 2 && Step(Lot(1, 1)) == 1
                && Step(Lot(1), Lot(2, split: true), Lot(3)) == 1
                && Items.KmhItemFacts.Of(new[] { Lot(1, split: true) }) == null, ""));
        }

        public static List<(string, bool, string)> Run()
        {
            var r = new List<(string, bool, string)>();
            PendingBacklog(r);
            LedgerScopedRollback(r);
            UncertainReversal(r);
            WoodStacks(r);
            SavedStackRows(r);
            WholeLotChoices(r);
            SaveGenerationOnDisk(r);
            long now    = DateTime.UtcNow.Ticks;
            long cutoff = now - TimeSpan.FromSeconds(120).Ticks;
            long old    = now - TimeSpan.FromSeconds(600).Ticks;
            long young  = now;
            var committed = new HashSet<string>(StringComparer.Ordinal) { "C" };
            var unsaved   = new HashSet<string>(StringComparer.Ordinal) { "U" };

            // Undoing removes a player's value, so the false-positive cases matter more here than the exploit case.
            r.Add(("Rollback undo: a commit the client no longer holds is undone",
                   TreasuryStore.ShouldUndoCommitted("X", old, committed, unsaved, cutoff), ""));
            r.Add(("Rollback undo: a commit the client still lists is LEFT ALONE",
                   !TreasuryStore.ShouldUndoCommitted("C", old, committed, unsaved, cutoff), ""));
            r.Add(("Rollback undo: unsaved-goods-gone is LEFT ALONE (mid-flight, next save finalises it)",
                   !TreasuryStore.ShouldUndoCommitted("U", old, committed, unsaved, cutoff), ""));
            r.Add(("Rollback undo: a fresh commit inside grace is LEFT ALONE",
                   !TreasuryStore.ShouldUndoCommitted("X", young, committed, unsaved, cutoff), ""));
            r.Add(("Rollback undo: a blank txn id is never acted on",
                   !TreasuryStore.ShouldUndoCommitted("", old, committed, unsaved, cutoff)
                   && !TreasuryStore.ShouldUndoCommitted(null, old, committed, unsaved, cutoff), ""));
            // An empty durable set is what a broken client sends, so the generation rule is asserted alongside it.
            r.Add(("Rollback undo: only a BACKWARDS generation counts as evidence",
                   TreasuryStore.SaveGenerationWentBackwards(9, 4)
                   && !TreasuryStore.SaveGenerationWentBackwards(4, 9)
                   && !TreasuryStore.SaveGenerationWentBackwards(9, 9)
                   && !TreasuryStore.SaveGenerationWentBackwards(0, 4)
                   && !TreasuryStore.SaveGenerationWentBackwards(9, 0), "0 = client reports none, never a rollback"));

            // Both paths run for every client that reports a generation, so creating a vault would leave empty rows forever.
            const string ghost = "__kmh_rollback_probe__diag";
            long seenForGhost = TreasuryStore.NoteSaveGeneration(ghost, 5);
            (int undone, int flagged) = TreasuryStore.ReverseRolledBackCommits(ghost, committed, unsaved, 120);
            bool ghostVault = TreasuryStore.HasVaultForUser(ghost);
            r.Add(("Rollback undo: tracking a save generation creates no treasury",
                   seenForGhost == 0 && !ghostVault, ghostVault ? "a vault was created for a player who has none" : ""));
            r.Add(("Rollback undo: undoing with no treasury is a no-op",
                   undone == 0 && flagged == 0 && !ghostVault, $"{undone} undone, {flagged} flagged"));

            // A vault at zero today may still hold history, so the refusals matter more than the removals.
            r.Add(("Prune: a never-touched vault is unused",
                   TreasuryStore.IsUnusedVault(new Dto.TreasurySnapshot { OwnerKey = "_personal:ghost" }), ""));
            r.Add(("Prune: silver in the vault protects it",
                   !TreasuryStore.IsUnusedVault(new Dto.TreasurySnapshot { SilverBalance = 1 }), ""));
            r.Add(("Prune: a spent-out vault keeps its history",
                   !TreasuryStore.IsUnusedVault(new Dto.TreasurySnapshot { LifetimeSilverIn = 500, LifetimeSilverOut = 500 }), "balance 0 but it held value"));
            r.Add(("Prune: a transaction record protects it",
                   !TreasuryStore.IsUnusedVault(new Dto.TreasurySnapshot
                   { RecentTransactions = new List<Dto.TreasuryTransaction> { new Dto.TreasuryTransaction() } }), "audit trail"));
            r.Add(("Prune: items protect it",
                   !TreasuryStore.IsUnusedVault(new Dto.TreasurySnapshot
                   { Items = new Dictionary<string, int> { { "Steel", 1 } } }), ""));
            r.Add(("Prune: a pending or committed deposit protects it",
                   !TreasuryStore.IsUnusedVault(new Dto.TreasurySnapshot
                   { PendingDeposits = new List<Dto.PendingDeposit> { new Dto.PendingDeposit() } })
                   && !TreasuryStore.IsUnusedVault(new Dto.TreasurySnapshot
                   { CommittedDeposits = new List<Dto.PendingDeposit> { new Dto.PendingDeposit() } }), ""));
            r.Add(("Prune: null is never pruned", !TreasuryStore.IsUnusedVault(null), ""));

            TreasuryStore.ReconcileVerdict v;
            r.Add(("Reconcile: durably-saved txn commits",
                (v = TreasuryStore.ReconcileVerdictFor("C", old, committed, unsaved, cutoff)) == TreasuryStore.ReconcileVerdict.Commit, v.ToString()));
            r.Add(("Reconcile: unsaved-goods-gone KEPT even when old (the fix)",
                (v = TreasuryStore.ReconcileVerdictFor("U", old, committed, unsaved, cutoff)) == TreasuryStore.ReconcileVerdict.Keep, v.ToString()));
            r.Add(("Reconcile: unknown + old reverts (real rollback)",
                (v = TreasuryStore.ReconcileVerdictFor("X", old, committed, unsaved, cutoff)) == TreasuryStore.ReconcileVerdict.Revert, v.ToString()));
            r.Add(("Reconcile: unknown + young kept (grace window)",
                (v = TreasuryStore.ReconcileVerdictFor("X", young, committed, unsaved, cutoff)) == TreasuryStore.ReconcileVerdict.Keep, v.ToString()));
            r.Add(("Reconcile: null sets don't throw, old unknown reverts",
                (v = TreasuryStore.ReconcileVerdictFor("X", old, null, null, cutoff)) == TreasuryStore.ReconcileVerdict.Revert, v.ToString()));
            // I-126: colony B's save cannot speak for colony A's deposit; A's own reconcile still reverts a real rollback.
            string la = new string('a', 32), lb = new string('b', 32);
            TreasuryStore.ReconcileVerdict other = TreasuryStore.ReconcileVerdictFor("X", old, committed, unsaved, cutoff, la, lb);
            TreasuryStore.ReconcileVerdict own = TreasuryStore.ReconcileVerdictFor("X", old, committed, unsaved, cutoff, la, la);
            TreasuryStore.ReconcileVerdict unknown = TreasuryStore.ReconcileVerdictFor("X", old, committed, unsaved, cutoff, "", lb);
            r.Add(("Reconcile: another colony's report keeps an old deposit; its own colony or an unknown one still reverts",
                other == TreasuryStore.ReconcileVerdict.Keep && own == TreasuryStore.ReconcileVerdict.Revert && unknown == TreasuryStore.ReconcileVerdict.Revert,
                $"other={other} own={own} unknown={unknown}"));

            bool backwards = TreasuryStore.SaveGenerationWentBackwards(seen: 12, incoming: 7);
            bool forward   = !TreasuryStore.SaveGenerationWentBackwards(seen: 7, incoming: 12);
            bool same      = !TreasuryStore.SaveGenerationWentBackwards(seen: 7, incoming: 7);
            bool oldClient = !TreasuryStore.SaveGenerationWentBackwards(seen: 12, incoming: 0)
                          && !TreasuryStore.SaveGenerationWentBackwards(seen: 0, incoming: 5);
            r.Add(("Save gen: a lower generation is flagged as a rollback", backwards, "12 -> 7 detected"));
            r.Add(("Save gen: forward/equal are not rollbacks", forward && same, "no false positive on normal play"));
            r.Add(("Save gen: 0 never counts (client doesn't report one)", oldClient, "old clients exempt"));

            return r;
        }
    }
}
