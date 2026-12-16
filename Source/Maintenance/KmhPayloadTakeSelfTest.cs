using System;
using System.Collections.Generic;
using KMHServerAddon.Features.Treasury;
using KMHServerAddon.Items;

namespace KMHServerAddon.Maintenance
{
    // Instances exist only after leaving the vault, so their row is written second; these crash between the writes.
    internal static class KmhPayloadTakeSelfTest
    {
        private static KmhThingPayload Sword(string fingerprint)
            => new KmhThingPayload
            {
                DefName = "MeleeWeapon_LongSword", StuffDefName = "Plasteel", Quality = 5,
                StackCount = 1, HitPoints = 180, MaxHitPoints = 200,
                ScribeXml = "<thing><def>MeleeWeapon_LongSword</def></thing>",
                Fingerprint = fingerprint,
            };

        private static int PayloadCount(string who)
            => TreasuryStore.GetSnapshotFor(who)?.ItemPayloads?.Count ?? 0;

        private static int PendingTakeCount(string who) => TreasuryStore.PendingTakesFor(who).Count;

        private static List<KmhThingPayload> Take(string who, out Transactions.KmhTransaction post)
        {
            post = Transactions.KmhTransactionRepository.PrepareTake(who, Transactions.KmhTxType.Listing, "selftest post", 0);
            return TreasuryStore.WithdrawPayloadsForTxn(
                who, "fp1", 1, post.TakeMarker, note: "selftest escrow", refundMarker: post.RefundMarker);
        }

        private static bool PendingOnDisk(string takeMarker)
        {
            foreach (string f in System.IO.Directory.GetFiles(Persistence.KmhDataPaths.TreasuryVaultDir, "*.json"))
                foreach (Newtonsoft.Json.Linq.JToken m in Newtonsoft.Json.Linq.JToken.Parse(System.IO.File.ReadAllText(f)).SelectTokens("$..pending_takes[*].marker"))
                    if ((string)m == takeMarker) return true;
            return false;
        }

        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe) => Diagnostics.KmhSelfTestResult.Check(r, name, probe);

            string Who() => "selftest_take_" + Guid.NewGuid().ToString("N").Substring(0, 8);

            Check("Payload deposit: reserve slots for the maximum accepted stack count, not every unit", () =>
            {
                string who = Who();
                try
                {
                    int room = TreasuryHandler.MaxPayloadsPerDeposit;
                    TreasuryStore.SeedSavedForTest(who, "", TreasuryStore.MaxPayloadStacksPerVault - room, pending: false);
                    // One more unit than slots, below the separate new-player value cap.
                    bool fits = TreasuryHandler.ItemPreflightForTest(who, "WoodLog", room + 1, true, out string why, out _);
                    TreasuryStore.SeedSavedForTest(who, "", 1, pending: true);
                    bool full = !TreasuryHandler.ItemPreflightForTest(who, "WoodLog", room + 1, true, out _, out _);
                    bool small = TreasuryHandler.ItemPreflightForTest(who, "WoodLog", 1, true, out _, out _);
                    return (fits && full && small, $"fits={fits} ({why}) stopped={full} small={small}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });

            Check("Payload delivery: reject 1,001 separate stacks before any debit or marker, allow exactly 1,000", () =>
            {
                string who = Who();
                try
                {
                    var lots = Enumerable.Range(1, 1_001).Select(i => new KmhThingPayload
                    {
                        DefName = "WoodLog", StackCount = 1, Fingerprint = "fp" + i, Fidelity = KmhThingPayload.FidelityFull,
                        ScribeXml = "<kmhthing><t><def>WoodLog</def></t></kmhthing>"
                    }).ToList();
                    if (TreasuryStore.DepositPayloads(who, lots) != 1_001) return (false, "seed");
                    var over = TreasuryStore.WithdrawPayloadsForDelivery(who, "fp1", 1_001, "take", "refund", 0, out bool blocked, out _);
                    bool untouched = over == null && blocked && PendingTakeCount(who) == 0
                        && TreasuryStore.StoredPayloadsForTest(who).Count == 1_001;
                    var at = TreasuryStore.WithdrawPayloadsForDelivery(who, "fp1", 1_000, "take", "refund", 75, out bool refused, out _);
                    bool exact = !refused && at?.Count == 1_000 && PendingTakeCount(who) == 1
                        && TreasuryStore.StoredPayloadsForTest(who).Count == 1;
                    return (untouched && exact, $"untouched={untouched} exact={exact}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });

            Check("Payload delivery: an amount the row cannot make exactly (too few units, or lots that cannot reach it) takes nothing", () =>
            {
                string who = Who();
                try
                {
                    var lots = new[] { "lotA", "lotB" }.Select(fp => new KmhThingPayload
                    {
                        DefName = "WoodLog", StackCount = 75, Fingerprint = fp, Fidelity = KmhThingPayload.FidelityFull,
                        ScribeXml = "<kmhthing><t><def>WoodLog</def></t></kmhthing>"
                    }).ToList();
                    if (TreasuryStore.DepositPayloads(who, lots) != 150) return (false, "seed");
                    var odd = TreasuryStore.WithdrawPayloadsForDelivery(who, "lotA", 100, "take1", "refund1", 0, out _, out bool shortLot);
                    var more = TreasuryStore.WithdrawPayloadsForDelivery(who, "lotA", 151, "take2", "refund2", 0, out _, out bool shortRow);
                    bool untouched = odd == null && more == null && shortLot && shortRow && PendingTakeCount(who) == 0
                        && TreasuryStore.StoredPayloadsForTest(who).Sum(p => p.StackCount) == 150;
                    var all = TreasuryStore.WithdrawPayloadsForDelivery(who, "lotA", 150, "take3", "refund3", 0, out _, out bool shortAll);
                    bool exact = !shortAll && all != null && all.Sum(p => p.StackCount) == 150
                        && TreasuryStore.StoredPayloadsForTest(who).Count == 0;
                    return (untouched && exact, $"untouched={untouched} (lot={shortLot} row={shortRow}) exact={exact}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });

            Check("Payload delivery: round each portion separately and never let a client hint bypass the stack cap", () =>
            {
                bool fits = !TreasuryStore.ExceedsDeliveryLimit(new[] { 2_997, 3 }, 3);
                bool split = TreasuryStore.ExceedsDeliveryLimit(new[] { 2_998, 2 }, 3);
                bool bounded = TreasuryStore.ExceedsDeliveryLimit(Enumerable.Repeat(1, 1_001), int.MaxValue);
                bool wide = TreasuryStore.ExceedsDeliveryLimit(new[] { int.MaxValue }, 75);
                return (fits && split && bounded && wide, $"fits={fits} split={split} bounded={bounded} wide={wide}");
            });

            Check("Payload take: the vault records what left, in the commit that removed it", () =>
            {
                string who = Who();
                try
                {
                    if (!TreasuryStore.DepositPayload(who, Sword("fp1"), "selftest")) return (false, "deposit");
                    List<KmhThingPayload> escrow = Take(who, out Transactions.KmhTransaction post);
                    if (escrow == null || escrow.Count != 1) return (false, "withdraw returned nothing");

                    // The row is deliberately NOT written: this is the instant the process is allowed to die.
                    Features.Treasury.Dto.PendingTake held =
                        TreasuryStore.PendingTakesFor(who).Find(p => p.TakeMarker == post.TakeMarker);
                    bool gone   = PayloadCount(who) == 0;
                    bool named  = held != null && held.Payloads.Count == 1;
                    // Reconstructing from a def name would lose exactly this, which is why the take is recorded whole.
                    bool intact = named && held.Payloads[0].Quality == 5 && held.Payloads[0].HitPoints == 180
                                  && held.Payloads[0].StuffDefName == "Plasteel"
                                  && !string.IsNullOrEmpty(held.Payloads[0].ScribeXml);
                    bool ok = gone && named && intact;
                    return (ok, ok ? "the vault holds the exact instances under the take marker"
                                  : $"leftVault={gone}, recorded={named}, stateIntact={intact}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });

            Check("Payload take: a full-state listing whose save and refund both fail keeps its row, and boot returns the item", () =>
            {
                string who = Who();
                try
                {
                    if (!TreasuryStore.DepositPayload(who, Sword("fp1"), "selftest")) return (false, "deposit");
                    // The take lands; from the listing's own save on, the disk refuses both it and the refund.
                    bool down = false;
                    long id;
                    using (Persistence.JsonFileStore.FailWritesForTest(p =>
                    {
                        if (p == Persistence.KmhDataPaths.MarketplaceFile) down = true;
                        return down && (p == Persistence.KmhDataPaths.MarketplaceFile || Persistence.KmhDataPaths.IsTreasuryStorePath(p))
                            ? "selftest: disk full" : null;
                    }))
                        id = Features.Marketplace.MarketplaceStore.PostPayload(who, "fp1", 1, 500, "public", 0, out _);

                    // The process dies before any retry: the vault and the ledger come back from disk, then boot recovers.
                    TreasuryStore.LoadFromDisk();
                    Transactions.KmhTransactionRepository.LoadFromDisk();
                    Transactions.KmhTransactionRepository.RecoverPendingForTest(who);
                    Transactions.KmhPayloadTakeRecovery.RecoverOnBoot(who);
                    int back = PayloadCount(who);
                    bool ok = id == 0 && down && back == 1;
                    return (ok, $"refused={id == 0} saveFailed={down} swords in the vault after boot={back}" + (back == 0 ? " - THE ITEM WAS DESTROYED" : ""));
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });

            Check("Payload take: a full-state post whose row cannot be written hands the item straight back", () =>
            {
                string who = Who();
                try
                {
                    if (!TreasuryStore.DepositPayload(who, Sword("fp1"), "selftest")) return (false, "deposit");
                    (long id, string why) posted;
                    using (Persistence.JsonFileStore.FailWritesForTest(p => p == Persistence.KmhDataPaths.TransactionLedgerFile ? "selftest: disk full" : null))
                        posted = Features.Auctions.AuctionStore.PostPayload(who, "fp1", 1, 100, 10, 0, 24, "public");
                    bool back = PayloadCount(who) == 1, released = PendingTakeCount(who) == 0;
                    bool ok = posted.id == 0 && back && released;
                    return (ok, $"refused={posted.id == 0} ({posted.why}) swordBack={back} takeReleased={released}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });

            Check("Payload take: a crash before the row is written returns the goods, once", () =>
            {
                string who = Who();
                try
                {
                    if (!TreasuryStore.DepositPayload(who, Sword("fp1"), "selftest")) return (false, "deposit");
                    Take(who, out _);

                    Transactions.KmhPayloadTakeRecovery.RecoverOnBoot(who);
                    bool back    = PayloadCount(who) == 1;
                    bool cleared = PendingTakeCount(who) == 0;
                    var restored = TreasuryStore.GetSnapshotFor(who)?.ItemPayloads;
                    bool intact  = back && restored[0].Quality == 5 && restored[0].HitPoints == 180;

                    // Recovery runs on every boot, and a second one must not mint a second sword.
                    Transactions.KmhPayloadTakeRecovery.RecoverOnBoot(who);
                    bool stillOne = PayloadCount(who) == 1;

                    bool ok = back && cleared && intact && stillOne;
                    return (ok, ok ? "returned with its state, the take forgotten, and idempotent on re-run"
                                  : $"returned={back}, cleared={cleared}, stateIntact={intact}, notDoubled={stillOne}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });

            Check("Payload take: once a row names the take, recovery hands back nothing", () =>
            {
                string who = Who();
                try
                {
                    if (!TreasuryStore.DepositPayload(who, Sword("fp1"), "selftest")) return (false, "deposit");
                    List<KmhThingPayload> escrow = Take(who, out Transactions.KmhTransaction post);
                    if (!Transactions.KmhTransactionRepository.CommitTake(post, escrow)) return (false, "CommitTake");

                    // Row landed, vault entry not cleared: returning them too is how one crash becomes two swords.
                    bool stillHeld = PendingTakeCount(who) == 1;
                    Transactions.KmhPayloadTakeRecovery.RecoverOnBoot(who);
                    bool notReturned = PayloadCount(who) == 0;
                    bool cleared     = PendingTakeCount(who) == 0;

                    Transactions.KmhTransactionRepository.Settle(post);
                    bool ok = stillHeld && notReturned && cleared;
                    return (ok, ok ? "the row owns them; the vault dropped its claim without paying"
                                  : $"heldBeforeRecovery={stillHeld}, notReturned={notReturned}, cleared={cleared}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });

            // Reverting an unsaved clear to pending lets recovery hand back goods the buyer kept once its row is pruned.
            Check("Payload take: a clear the vault cannot save stays cleared, and the save retry writes it", () =>
            {
                string who = Who();
                try
                {
                    if (!TreasuryStore.DepositPayload(who, Sword("fp1"), "selftest")) return (false, "deposit");
                    List<KmhThingPayload> escrow = Take(who, out Transactions.KmhTransaction post);
                    if (!Transactions.KmhTransactionRepository.CommitTake(post, escrow)) return (false, "CommitTake");

                    bool cleared;
                    using (Persistence.JsonFileStore.FailWritesForTest(p => Persistence.KmhDataPaths.IsTreasuryStorePath(p) ? "injected: disk full" : null))
                        cleared = TreasuryStore.ClearPendingTake(who, post.TakeMarker);
                    bool clearedInMemory = PendingTakeCount(who) == 0;
                    bool pendingOnDisk = PendingOnDisk(post.TakeMarker);
                    TreasuryStore.SaveToDisk();
                    bool writtenByRetry = !PendingOnDisk(post.TakeMarker);
                    Transactions.KmhTransactionRepository.Settle(post);
                    bool ok = cleared && clearedInMemory && pendingOnDisk && writtenByRetry;
                    return (ok, ok ? "cleared now, written by the next save"
                                  : $"reportedCleared={cleared}, clearedInMemory={clearedInMemory}, stillOnDiskAfterFailure={pendingOnDisk}, writtenByRetry={writtenByRetry}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });

            Check("Payload take: the inline refund and recovery cannot both pay it back", () =>
            {
                string who = Who();
                try
                {
                    if (!TreasuryStore.DepositPayload(who, Sword("fp1"), "selftest")) return (false, "deposit");
                    List<KmhThingPayload> escrow = Take(who, out Transactions.KmhTransaction post);

                    TreasuryStore.ReturnPendingTake(who, post.TakeMarker, post.RefundMarker, escrow,
                                                    "selftest inline refund");
                    bool backOnce = PayloadCount(who) == 1;

                    // Recovery replays the same goods on the same refund key, which must not pay them out again; then
                    // the real recoveries run over this player too.
                    TreasuryStore.DepositEscrowOnce(who, post.RefundMarker, 0, null, escrow, "selftest replay");
                    Transactions.KmhTransactionRepository.RecoverPendingForTest(who);
                    Transactions.KmhPayloadTakeRecovery.RecoverOnBoot(who);
                    bool stillOnce = PayloadCount(who) == 1;

                    bool ok = backOnce && stillOnce;
                    return (ok, ok ? "the refund marker is the single key, so the goods return exactly once"
                                  : $"returned={backOnce}, notDoubled={stillOnce} ({PayloadCount(who)} in vault)");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });

            // Two genepacks, two crated buildings or a biocoded and a plain gun agree on every field but the blob.
            KmhThingPayload Pack(string fp, string gene) => new KmhThingPayload
            {
                DefName = "Genepack", StackCount = 1, Quality = -1, HitPoints = 100, MaxHitPoints = 100, Fingerprint = fp,
                ScribeXml = "<kmhthing><t><def>Genepack</def><genes><li>" + gene + "</li></genes></t></kmhthing>",
            };
            string Genes(List<KmhThingPayload> l)
            {
                var g = new List<string>();
                foreach (KmhThingPayload p in l ?? new List<KmhThingPayload>()) g.Add(p.ScribeXml.Contains("Robust") ? "Robust" : "Delicate");
                return string.Join(",", g);
            }

            Check("Payload rows: items differing only in saved state are separate rows, and a take of 2 from one takes only it", () =>
            {
                string who = Who();
                try
                {
                    if (!TreasuryStore.DepositPayload(who, Pack("fp-robust", "Gene_Robust"), "selftest")
                        || !TreasuryStore.DepositPayload(who, Pack("fp-delicate", "Gene_Delicate"), "selftest")) return (false, "deposit");
                    int rows = PayloadCount(who);
                    List<KmhThingPayload> got = TreasuryStore.WithdrawPayloads(who, "fp-robust", 2, "selftest");
                    string left = Genes(TreasuryStore.StoredPayloadsForTest(who));
                    bool ok = rows == 2 && Genes(got) == "Robust" && left == "Delicate";
                    return (ok, $"rows={rows} took='{Genes(got)}' left='{left}'");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });

            Check("Payload rows: items that differ only in their own thing id share a row, and a take of 2 takes both", () =>
            {
                string who = Who();
                KmhThingPayload Twin(string fp, string id) => new KmhThingPayload
                {
                    DefName = "Genepack", StackCount = 1, Quality = -1, HitPoints = 100, MaxHitPoints = 100, Fingerprint = fp,
                    ScribeXml = "<kmhthing><t><def>Genepack</def><id>" + id + "</id><genes><li>Gene_Robust</li></genes></t></kmhthing>",
                };
                try
                {
                    if (!TreasuryStore.DepositPayload(who, Twin("fp-twin-a", "Genepack101"), "selftest")
                        || !TreasuryStore.DepositPayload(who, Twin("fp-twin-b", "Genepack102"), "selftest")) return (false, "deposit");
                    int rows = PayloadCount(who);
                    List<KmhThingPayload> got = TreasuryStore.WithdrawPayloads(who, "fp-twin-a", 2, "selftest");
                    bool ok = rows == 1 && got != null && got.Count == 2;
                    return (ok, $"rows={rows} took={got?.Count ?? 0}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });

            Check("Payload rows: a client-chosen duplicate fingerprint cannot pull a different item into a take", () =>
            {
                string who = Who();
                try
                {
                    if (!TreasuryStore.DepositPayload(who, Pack("fp-same", "Gene_Robust"), "selftest")
                        || !TreasuryStore.DepositPayload(who, Pack("fp-same", "Gene_Delicate"), "selftest")) return (false, "deposit");
                    List<KmhThingPayload> got = TreasuryStore.WithdrawPayloads(who, "fp-same", 2, "selftest");
                    string left = Genes(TreasuryStore.StoredPayloadsForTest(who));
                    bool ok = Genes(got) == "Robust" && left == "Delicate";
                    return (ok, $"took='{Genes(got)}' left='{left}'");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });

            return r;
        }
    }
}
