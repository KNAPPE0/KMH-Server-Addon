using System;
using System.Collections.Generic;
using KMHServerAddon.Features.Treasury;
using KMHServerAddon.Transactions;

namespace KMHServerAddon.Features.Marketplace
{
    // Every other marketplace check takes a path that RETURNS, so none reaches a crash state. Value is counted everywhere,
    // house pool and recovery holds included, or a kept payout reads as a refund.
    internal static class KmhMarketplaceRestartSelfTest
    {
        private const string Steel = "Steel";
        private static string User(string tag) => $"selftest_rs{tag}_" + Guid.NewGuid().ToString("N").Substring(0, 8);

        private struct Ledger
        {
            public long BuyerSilver, SellerSilver, HousePool, HeldSilver;
            public int BuyerItems, SellerItems, ListingItems, HeldItems;

            public long TotalSilver => BuyerSilver + SellerSilver + HousePool + HeldSilver;
            public int TotalItems => BuyerItems + SellerItems + ListingItems + HeldItems;
            public override string ToString()
                => $"silver(buyer {BuyerSilver} seller {SellerSilver} house {HousePool} held {HeldSilver} = {TotalSilver}) "
                 + $"items(buyer {BuyerItems} seller {SellerItems} listing {ListingItems} held {HeldItems} = {TotalItems})";
        }

        private static int ItemsOf(string user) => TreasuryStore.UnitsOfForTest(user, Steel);

        private static int ItemsInListing(string seller, long listingId)
        {
            Dto.MarketplaceSnapshot snap = MarketplaceStore.BuildSnapshot(seller);
            if (snap?.Listings != null)
                foreach (Dto.MarketplaceListing l in snap.Listings)
                    if (l.Id == listingId) return l.RemainingQty;
            return 0;
        }

        // Value a failed delivery parked still counts, or "parked for triage" reads the same as "gone".
        private static void AddHolds(ref Ledger g, string user)
        {
            (long silver, int items) = Recovery.RecoveryStore.HeldTotalsForTest(user);
            g.HeldSilver += silver; g.HeldItems += items;
        }

        // A mid-flight sale is an IOU an operator can see, not a loss, but only while some open ledger row names it.
        private static (long Silver, int Items) OwedByLedger(string buyer, string seller)
            => KmhTransactionRepository.OwedToForTest(buyer, seller, Steel);

        private static Ledger Measure(string buyer, string seller, long listingId)
        {
            var g = new Ledger
            {
                BuyerSilver = TreasuryStore.GetPersonalSilver(buyer),
                SellerSilver = TreasuryStore.GetPersonalSilver(seller),
                HousePool = MarketplaceStore.HousePoolBalance(),
                BuyerItems = ItemsOf(buyer),
                SellerItems = ItemsOf(seller),
                ListingItems = ItemsInListing(seller, listingId),
            };
            AddHolds(ref g, buyer);
            AddHolds(ref g, seller);
            return g;
        }

        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();

            // A cancel must not return units a buy took in between, or that buy is delivered AND refunded; timing alone does it.
            foreach (bool expire in new[] { false, true })
            {
                string name = expire ? "Marketplace: a purchase landing in the middle of an expiry is never refunded too"
                                     : "Marketplace: a purchase landing in the middle of a cancel is never refunded too";
                string seller = User("s"), buyer = User("b");
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 10, "selftest seed")) { r.Add((name, false, "seed goods")); continue; }
                    if (!TreasuryStore.DepositSilver(buyer, 5000, "selftest seed")) { r.Add((name, false, "seed silver")); continue; }
                    long listingId = MarketplaceStore.Post(seller, Steel, 10, 10, "public", 0, out string postWhy);
                    if (listingId == 0) { r.Add((name, false, "post: " + postWhy)); continue; }
                    int bought = 0, interrupted = 0;
                    bool closed, blockedFull = false;
                    MarketplaceStore.AtStorePhaseForTest = p =>
                    {
                        if (p != "cancel-recorded" && p != "expiry-recorded") return;
                        if (interrupted++ > 0) return;
                        blockedFull = !MarketplaceStore.Buy(buyer, listingId, 10, out _, out _, out _);
                        MarketplaceStore.Buy(buyer, listingId, 9, out _, out bought, out _);
                    };
                    try { closed = expire ? MarketplaceStore.ExpireListing(listingId, out _, out _, out _) : MarketplaceStore.Cancel(seller, listingId); }
                    finally { MarketplaceStore.AtStorePhaseForTest = null; }

                    int sellerItems = ItemsOf(seller), buyerItems = ItemsOf(buyer), listed = ItemsInListing(seller, listingId);
                    r.Add(($"Marketplace: a full sale cannot remove a listing while its {(expire ? "expiry" : "cancellation")} refund is being recorded",
                        blockedFull && buyerItems == 9, $"blocked={blockedFull}, buyer received {buyerItems}"));
                    bool ok = closed && bought == 9 && sellerItems + buyerItems + listed == 10 && buyerItems == 9 && sellerItems == 1;
                    r.Add((name, ok, $"bought {bought}; seller {sellerItems} + buyer {buyerItems} + still listed {listed} = {sellerItems + buyerItems + listed} of 10"));
                }
                finally
                {
                    MarketplaceStore.AtStorePhaseForTest = null;
                    TreasuryStore.PurgeOwnerForTest(seller);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                }
            }

            // The other order: a buy reserved before the cancel looked, then failed to pay and put its units back mid-cancel.
            {
                const string name = "Marketplace: units a failed purchase puts back during a cancel go home, not out with the listing";
                string seller = User("s"), buyer = User("b");
                var reserved = new System.Threading.ManualResetEventSlim(false);
                var go = new System.Threading.ManualResetEventSlim(false);
                System.Threading.Tasks.Task<bool> buy = null;
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 10, "selftest seed")) throw new InvalidOperationException("seed goods");
                    long listingId = MarketplaceStore.Post(seller, Steel, 10, 10, "public", 0, out string postWhy);
                    if (listingId == 0) throw new InvalidOperationException("post: " + postWhy);
                    // The buyer has no silver: the buy reserves 4 units, then cannot pay.
                    // Durable writes on a slow disk take seconds each, so every wait allows 30 s.
                    MarketplaceStore.AtBuyPhaseForTest = p => { if (p == "recorded") { reserved.Set(); go.Wait(30000); } };
                    buy = System.Threading.Tasks.Task.Run(() => MarketplaceStore.Buy(buyer, listingId, 4, out _, out _, out _));
                    bool closed = false;
                    int interrupted = 0;
                    if (reserved.Wait(30000))
                    {
                        MarketplaceStore.AtStorePhaseForTest = p =>
                        {
                            if (p != "cancel-recorded" || interrupted++ > 0) return;
                            go.Set();
                            buy.Wait(30000);
                        };
                        try { closed = MarketplaceStore.Cancel(seller, listingId); }
                        finally { MarketplaceStore.AtStorePhaseForTest = null; }
                    }
                    go.Set();
                    bool bought = buy.Wait(30000) && buy.Result;
                    int sellerItems = ItemsOf(seller), listed = ItemsInListing(seller, listingId);
                    bool ok = closed && interrupted > 0 && !bought && sellerItems == 10 && listed == 0;
                    r.Add((name, ok, ok ? "all 10 back with the seller"
                                        : $"closed={closed}, interleaved={interrupted > 0}, bought={bought}, seller {sellerItems} + still listed {listed} of 10"
                                          + (sellerItems + listed < 10 ? " - UNITS LOST WITH THE LISTING" : "")));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    go.Set();
                    buy?.Wait(30000);
                    MarketplaceStore.AtBuyPhaseForTest = null;
                    MarketplaceStore.AtStorePhaseForTest = null;
                    TreasuryStore.PurgeOwnerForTest(seller);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                }
            }

            (bool ok, string detail) AtPhase(string phase, int buyerSilver = 5000)
            {
                string seller = User("s"), buyer = User("b");
                long listingId = 0;
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 20, "selftest seed")) return (false, "seed goods");
                    if (!TreasuryStore.DepositSilver(buyer, buyerSilver, "selftest seed")) return (false, "seed silver");
                    listingId = MarketplaceStore.Post(seller, Steel, 20, 100, "public", 0, out string why);
                    if (listingId == 0) return (false, "post: " + why);

                    Ledger before = Measure(buyer, seller, listingId);

                    // Stops Buy exactly as a crash would, with every durable row so far written by the real code.
                    var cut = new Diagnostics.KmhSelfTestResult.CrashPoint(phase);
                    MarketplaceStore.AtBuyPhaseForTest = cut.At;
                    bool returned;
                    try
                    {
                        returned = MarketplaceStore.Buy(buyer, listingId, 8, out _, out _, out _,
                                                        "op-" + Guid.NewGuid().ToString("N"));
                    }
                    catch (OperationCanceledException) { returned = false; }
                    finally { MarketplaceStore.AtBuyPhaseForTest = null; }
                    if (phase != "" && !cut.Fired) return (false, $"the buy never reached '{phase}', so nothing was interrupted");

                    // Main's boot order on the ledger as last written: a leg paid but not cleared on disk must not pay again.
                    KmhTransactionRepository.LoadFromDisk();
                    KmhTransactionRepository.RecoverOnBoot();
                    MarketplaceStore.RecoverPendingReserves();

                    Ledger after = Measure(buyer, seller, listingId);
                    (long owedSilver, int owedItems) = OwedByLedger(buyer, seller);

                    long silverDelta = after.TotalSilver - before.TotalSilver;
                    int itemsDelta = after.TotalItems - before.TotalItems;

                    bool noSilverMinted = silverDelta <= 0;
                    bool noItemsMinted = itemsDelta <= 0;
                    bool silverAccounted = -silverDelta <= owedSilver;
                    bool itemsAccounted = -itemsDelta <= owedItems;
                    // The one shape conservation cannot see: refunded in full, goods kept.
                    bool buyerKeptBoth = after.BuyerSilver == before.BuyerSilver && after.BuyerItems > 0;
                    // Boot either finishes the sale or undoes it; one left owed waits on an operator for nothing.
                    bool settled = owedSilver == 0 && owedItems == 0;

                    bool ok = noSilverMinted && noItemsMinted && silverAccounted && itemsAccounted && !buyerKeptBoth && settled;
                    return (ok, ok
                        ? $"silver {silverDelta:+#;-#;0}, items {itemsDelta:+#;-#;0}, ledger owes "
                          + $"{owedSilver} silver and {owedItems} item(s){(returned ? " (the buy completed)" : "")}"
                        : $"BEFORE {before} -> AFTER {after} | ledger owes {owedSilver} silver, {owedItems} item(s)"
                          + (noSilverMinted ? "" : $" | SILVER MINTED {silverDelta:+#;-#;0}")
                          + (noItemsMinted ? "" : $" | ITEMS MINTED {itemsDelta:+#;-#;0}")
                          + (silverAccounted ? "" : $" | {-silverDelta} SILVER LOST, NOTHING OWES IT")
                          + (itemsAccounted ? "" : $" | {-itemsDelta} ITEM(S) LOST, NOTHING OWES THEM")
                          + (buyerKeptBoth ? " | THE BUYER KEPT THE SILVER AND THE GOODS" : "")
                          + (settled ? "" : " | BOOT LEFT THE SALE OPEN"));
                }
                finally
                {
                    MarketplaceStore.AtBuyPhaseForTest = null;
                    if (listingId != 0) MarketplaceStore.Cancel(seller, listingId);
                    TreasuryStore.PurgeOwnerForTest(seller);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                    Recovery.RecoveryStore.ClearUser(seller);
                    Recovery.RecoveryStore.ClearUser(buyer);
                }
            }

            void Phase(string phase, string what, int buyerSilver = 5000)
            {
                string name = $"Marketplace restart: a crash {what} conserves value";
                try { (bool ok, string detail) = AtPhase(phase, buyerSilver); r.Add((name, ok, detail)); }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
            }

            Phase("reserved",  "after the units leave the listing, before the ledger knows");
            Phase("recorded",  "after the intent is durable, before the buyer is charged");
            Phase("charged",   "after the buyer is charged, before the record is approved");
            Phase("approved",  "after the record is approved, before the taxes are taken");
            Phase("settled",   "after the taxes are taken, before the seller is paid");
            Phase("charge-failed", "after a refused charge returns the units, before the row says so", buyerSilver: 100);
            Phase("paid",      "after the seller is paid, before the goods are delivered");
            Phase("delivered", "after the goods are delivered, before the record is closed");
            Phase("",          "nowhere (the sale completes)");

            {
                const string name = "Marketplace restart: an interrupted reservation returns its valid goods and holds an invalid one in recovery, once";
                string seller = User("s");
                try
                {
                    Items.KmhThingPayload Lot(string def, string blobDef) => new Items.KmhThingPayload
                    {
                        DefName = def, StackCount = 5, Fingerprint = "fp-" + def + blobDef, Fidelity = Items.KmhThingPayload.FidelityFull,
                        ScribeXml = $"<kmhthing><t><def>{blobDef}</def></t></kmhthing>"
                    };
                    string tx = "selftest-reserve-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    for (int boot = 0; boot < 2; boot++)
                    {
                        MarketplaceStore.PlantPendingReserveForTest(seller, tx, new List<Items.KmhThingPayload> { Lot("WoodLog", "WoodLog"), Lot("Steel", "WoodLog") });
                        MarketplaceStore.RecoverPendingReserves();
                    }
                    int stored = TreasuryStore.StoredPayloadsForTest(seller).Sum(p => p.StackCount);
                    (long _, int held) = Recovery.RecoveryStore.HeldTotalsForTest(seller);
                    r.Add((name, stored == 5 && held == 5, $"in vault {stored}, held {held}"));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally { TreasuryStore.PurgeOwnerForTest(seller); Recovery.RecoveryStore.ClearUser(seller); }
            }

            {
                const string name = "Marketplace restart: units a refused charge put back, in a listing the disk never took, come back at boot";
                string seller = User("s"), buyer = User("b");
                long listingId = 0;
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 20, "selftest seed") || !TreasuryStore.DepositSilver(buyer, 100, "selftest seed"))
                        throw new InvalidOperationException("seed");
                    listingId = MarketplaceStore.Post(seller, Steel, 20, 100, "public", 0, out string why);
                    if (listingId == 0) throw new InvalidOperationException("post: " + why);
                    IDisposable down = null;
                    MarketplaceStore.AtBuyPhaseForTest = p =>
                    {
                        if (p == "recorded" && down == null) down = Persistence.JsonFileStore.FailWritesForTest(f => f == Persistence.KmhDataPaths.MarketplaceFile ? "selftest: disk full" : null);
                    };
                    bool bought, diskWentDown;
                    try { bought = MarketplaceStore.Buy(buyer, listingId, 8, out _, out _, out _, "op-" + Guid.NewGuid().ToString("N")); }
                    finally { MarketplaceStore.AtBuyPhaseForTest = null; diskWentDown = down != null; down?.Dispose(); }
                    if (!diskWentDown) throw new InvalidOperationException("the buy never reached 'recorded', so the disk never went down");

                    // The process dies before the save retry: every store comes back from disk, then boot recovers.
                    MarketplaceStore.LoadFromDisk();
                    KmhTransactionRepository.LoadFromDisk();
                    KmhTransactionRepository.RecoverOnBoot();
                    MarketplaceStore.RecoverPendingReserves();
                    int listed = ItemsInListing(seller, listingId), home = ItemsOf(seller), buyerGot = ItemsOf(buyer);
                    bool ok = !bought && listed + home == 20 && buyerGot == 0;
                    r.Add((name, ok, $"refused={!bought}; listed {listed} + seller {home} = {listed + home} of 20; buyer {buyerGot}"
                                   + (listed + home < 20 ? " - RESERVED UNITS LOST" : "")));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    MarketplaceStore.AtBuyPhaseForTest = null;
                    if (listingId != 0) MarketplaceStore.Cancel(seller, listingId);
                    TreasuryStore.PurgeOwnerForTest(seller);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                    Recovery.RecoveryStore.ClearUser(seller);
                    Recovery.RecoveryStore.ClearUser(buyer);
                }
            }

            {
                const string name = "Marketplace restart: a sale stranded before a reset closes unpaid at boot, never paying into the wiped vaults";
                string seller = User("s"), buyer = User("b");
                long listingId = 0;
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 20, "selftest seed") || !TreasuryStore.DepositSilver(buyer, 5000, "selftest seed"))
                        throw new InvalidOperationException("seed");
                    listingId = MarketplaceStore.Post(seller, Steel, 20, 100, "public", 0, out string why);
                    if (listingId == 0) throw new InvalidOperationException("post: " + why);
                    long sellerBefore = TreasuryStore.GetPersonalSilver(seller);
                    MarketplaceStore.AtBuyPhaseForTest = p => { if (p == "settled") throw new OperationCanceledException("selftest: process died at " + p); };
                    try { MarketplaceStore.Buy(buyer, listingId, 8, out _, out _, out _, "op-" + Guid.NewGuid().ToString("N")); }
                    catch (OperationCanceledException) { }
                    finally { MarketplaceStore.AtBuyPhaseForTest = null; }
                    int stranded = KmhTransactionRepository.PendingCountFor(buyer);

                    Economy.KmhEconomyReset.BumpDataGeneration("selftest: a reset between the crash and the boot");
                    KmhTransactionRepository.RecoverPendingForTest(buyer);
                    int open = KmhTransactionRepository.PendingCountFor(buyer);
                    long paid = TreasuryStore.GetPersonalSilver(seller) - sellerBefore;
                    bool ok = stranded >= 1 && open == 0 && paid == 0;
                    r.Add((name, ok, $"stranded {stranded}, open after the boot {open}, paid to the seller {paid}"));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    MarketplaceStore.AtBuyPhaseForTest = null;
                    if (listingId != 0) MarketplaceStore.Cancel(seller, listingId);
                    TreasuryStore.PurgeOwnerForTest(seller);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                    Recovery.RecoveryStore.ClearUser(seller);
                    Recovery.RecoveryStore.ClearUser(buyer);
                }
            }

            // The reset destroys one side on purpose; the other side was never theirs to lose.
            foreach (bool resetBuyer in new[] { true, false })
            {
                string name = resetBuyer ? "Marketplace restart: resetting the buyer of a stranded sale still pays the seller"
                                         : "Marketplace restart: resetting the seller of a stranded sale still hands the buyer the goods";
                string seller = User("s"), buyer = User("b");
                string reset = resetBuyer ? buyer : seller;
                long listingId = 0;
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 20, "selftest seed") || !TreasuryStore.DepositSilver(buyer, 5000, "selftest seed"))
                        throw new InvalidOperationException("seed");
                    listingId = MarketplaceStore.Post(seller, Steel, 20, 100, "public", 0, out string why);
                    if (listingId == 0) throw new InvalidOperationException("post: " + why);
                    long sellerBefore = TreasuryStore.GetPersonalSilver(seller);
                    MarketplaceStore.AtBuyPhaseForTest = p => { if (p == "settled") throw new OperationCanceledException("selftest: process died at " + p); };
                    try { MarketplaceStore.Buy(buyer, listingId, 8, out _, out _, out _, "op-" + Guid.NewGuid().ToString("N")); }
                    catch (OperationCanceledException) { }
                    finally { MarketplaceStore.AtBuyPhaseForTest = null; }
                    int stranded = KmhTransactionRepository.PendingCountFor(buyer);

                    if (!Economy.KmhEconomyReset.Begin(reset, "", out string beginWhy)) throw new InvalidOperationException("begin: " + beginWhy);
                    Economy.KmhEconomyReset.Run(reset);
                    bool finished = !Economy.KmhEconomyReset.InProgress;
                    long paid = TreasuryStore.GetPersonalSilver(seller) - sellerBefore;
                    int goods = ItemsOf(buyer);
                    bool whole = resetBuyer ? paid > 0 : goods == 8;
                    bool wiped = resetBuyer ? goods == 0 && TreasuryStore.GetPersonalSilver(buyer) == 0 : TreasuryStore.GetPersonalSilver(seller) == 0;
                    bool ok = stranded >= 1 && finished && whole && wiped && KmhTransactionRepository.PendingCountFor(buyer) == 0;
                    r.Add((name, ok, $"stranded {stranded}, reset finished {finished}, seller paid {paid}, buyer holds {goods} Steel"
                                   + (whole ? "" : resetBuyer ? " - THE SELLER LOST THE SALE" : " - THE BUYER PAID FOR NOTHING")
                                   + (wiped ? "" : " - THE RESET PLAYER KEPT VALUE")));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    MarketplaceStore.AtBuyPhaseForTest = null;
                    if (listingId != 0) MarketplaceStore.Cancel(seller, listingId);
                    KmhTransactionRepository.AbortAllFor(buyer);
                    if (Economy.KmhEconomyReset.Resetting(reset)) Economy.KmhEconomyReset.ResetForTest();
                    Economy.EconomyResetStore.Forget(reset);
                    TreasuryStore.PurgeOwnerForTest(seller);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                    Recovery.RecoveryStore.ClearUser(seller);
                    Recovery.RecoveryStore.ClearUser(buyer);
                }
            }

            // Closing the step with the seller unpaid would leave a row the boot then closes as stale, unpaid for good.
            {
                const string name = "Marketplace restart: a reset that cannot pay the other side yet waits, and pays the seller once the disk recovers";
                string seller = User("s"), buyer = User("b");
                long listingId = 0;
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 20, "selftest seed") || !TreasuryStore.DepositSilver(buyer, 5000, "selftest seed"))
                        throw new InvalidOperationException("seed");
                    listingId = MarketplaceStore.Post(seller, Steel, 20, 100, "public", 0, out string why);
                    if (listingId == 0) throw new InvalidOperationException("post: " + why);
                    long sellerBefore = TreasuryStore.GetPersonalSilver(seller);
                    MarketplaceStore.AtBuyPhaseForTest = p => { if (p == "settled") throw new OperationCanceledException("selftest: process died at " + p); };
                    try { MarketplaceStore.Buy(buyer, listingId, 8, out _, out _, out _, "op-" + Guid.NewGuid().ToString("N")); }
                    catch (OperationCanceledException) { }
                    finally { MarketplaceStore.AtBuyPhaseForTest = null; }

                    if (!Economy.KmhEconomyReset.Begin(buyer, "", out string beginWhy)) throw new InvalidOperationException("begin: " + beginWhy);
                    using (Persistence.JsonFileStore.FailWritesForTest(p => Persistence.KmhDataPaths.IsTreasuryStorePath(p) ? "selftest: disk full" : null))
                        Economy.KmhEconomyReset.Run(buyer);
                    bool waited = Economy.KmhEconomyReset.Resetting(buyer) && TreasuryStore.GetPersonalSilver(seller) == sellerBefore;
                    Economy.KmhEconomyReset.ResumeStalled();
                    long paid = TreasuryStore.GetPersonalSilver(seller) - sellerBefore;
                    bool ok = waited && !Economy.KmhEconomyReset.InProgress && paid > 0 && KmhTransactionRepository.PendingCountFor(buyer) == 0;
                    r.Add((name, ok, $"waitedWhileUnwritable={waited} finishedByRetry={!Economy.KmhEconomyReset.InProgress} seller paid {paid}"
                                   + (paid > 0 ? "" : " - THE SELLER LOST THE SALE")));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    MarketplaceStore.AtBuyPhaseForTest = null;
                    Persistence.JsonFileStore.ClearFailureStateForTest();
                    if (listingId != 0) MarketplaceStore.Cancel(seller, listingId);
                    KmhTransactionRepository.AbortAllFor(buyer);
                    if (Economy.KmhEconomyReset.Resetting(buyer)) Economy.KmhEconomyReset.ResetForTest();
                    Economy.EconomyResetStore.Forget(buyer);
                    TreasuryStore.PurgeOwnerForTest(seller);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                    Recovery.RecoveryStore.ClearUser(seller);
                    Recovery.RecoveryStore.ClearUser(buyer);
                }
            }

            // Returned goods must carry a marker, or a crash before Settle lets boot recovery return them a second time.
            void ReturnPhase(string phase, string what, bool expire)
            {
                string name = $"Marketplace restart: a crash {what} returns the goods once";
                string seller = User("s");
                long listingId = 0;
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 20, "selftest seed")) { r.Add((name, false, "seed goods")); return; }
                    listingId = MarketplaceStore.Post(seller, Steel, 20, 100, "public", 0, out string why);
                    if (listingId == 0) { r.Add((name, false, "post: " + why)); return; }
                    int afterPost = ItemsOf(seller);

                    var cut = new Diagnostics.KmhSelfTestResult.CrashPoint(phase);
                    MarketplaceStore.AtStorePhaseForTest = cut.At;
                    try
                    {
                        if (expire) MarketplaceStore.ExpireListing(listingId, out _, out _, out _);
                        else MarketplaceStore.Cancel(seller, listingId);
                    }
                    catch (OperationCanceledException) { }
                    finally { MarketplaceStore.AtStorePhaseForTest = null; }
                    if (!cut.Fired) { r.Add((name, false, $"the close never reached '{phase}', so nothing was interrupted")); return; }

                    KmhTransactionRepository.RecoverOnBoot();
                    MarketplaceStore.RecoverPendingReserves();

                    int back = ItemsOf(seller);
                    bool ok = afterPost == 0 && back == 20 && ItemsInListing(seller, listingId) == 0;
                    r.Add((name, ok, ok ? "20 posted, 20 back, nothing left listed"
                                        : $"afterPost={afterPost} back={back} stillListed={ItemsInListing(seller, listingId)}"
                                          + (back > 20 ? " - GOODS MINTED ON RECOVERY" : "")));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    MarketplaceStore.AtStorePhaseForTest = null;
                    TreasuryStore.PurgeOwnerForTest(seller);
                    Recovery.RecoveryStore.ClearUser(seller);
                }
            }

            ReturnPhase("cancel-returned", "after a cancelled listing's goods go back, before the record is closed", expire: false);
            ReturnPhase("expire-returned", "after an expired listing's goods go back, before the record is closed", expire: true);

            // Recovery must not pay out a row whose listing still holds the goods, crashed before the store's own save.
            void BeforeRemoval(string phase, string what, bool crashPost)
            {
                string name = $"Marketplace restart: a crash {what} leaves the goods in one place";
                string seller = User("s");
                long listingId = 0;
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 20, "selftest seed")) { r.Add((name, false, "seed goods")); return; }
                    var cut = new Diagnostics.KmhSelfTestResult.CrashPoint(phase);
                    try
                    {
                        if (!crashPost) listingId = MarketplaceStore.Post(seller, Steel, 20, 100, "public", 0, out _);
                        MarketplaceStore.AtStorePhaseForTest = cut.At;
                        if (crashPost) MarketplaceStore.Post(seller, Steel, 20, 100, "public", 0, out _);
                        else MarketplaceStore.Cancel(seller, listingId);
                    }
                    catch (OperationCanceledException) { }
                    finally { MarketplaceStore.AtStorePhaseForTest = null; }
                    if (!cut.Fired) { r.Add((name, false, $"the run never reached '{phase}', so nothing was interrupted")); return; }

                    if (listingId == 0)
                        foreach (Dto.MarketplaceListing l in MarketplaceStore.BuildSnapshot(seller)?.Listings ?? new List<Dto.MarketplaceListing>())
                            if (l.SellerUsername == seller) listingId = l.Id;

                    KmhTransactionRepository.RecoverOnBoot();
                    int inVault = ItemsOf(seller), listed = ItemsInListing(seller, listingId);

                    MarketplaceStore.Cancel(seller, listingId);
                    int finalVault = ItemsOf(seller), finalListed = ItemsInListing(seller, listingId);

                    bool ok = inVault + listed == 20 && finalVault == 20 && finalListed == 0;
                    r.Add((name, ok, ok ? $"after recovery {inVault} in vault + {listed} listed; after cancel 20 in vault"
                                        : $"after recovery vault={inVault} listed={listed}; after cancel vault={finalVault} listed={finalListed}"
                                          + (finalVault + finalListed > 20 ? " - GOODS MINTED ON RECOVERY" : "")));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    MarketplaceStore.AtStorePhaseForTest = null;
                    TreasuryStore.PurgeOwnerForTest(seller);
                    Recovery.RecoveryStore.ClearUser(seller);
                }
            }

            // A refused Delivered write must fail the sale, or it is paid out and then refunded again at the next boot.
            {
                const string name = "Marketplace: a sale whose Delivered record is refused is refunded, not paid and then refunded too";
                string seller = User("s"), buyer = User("b");
                long listingId = 0;
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 20, "selftest seed")) throw new InvalidOperationException("seed goods");
                    if (!TreasuryStore.DepositSilver(buyer, 5000, "selftest seed")) throw new InvalidOperationException("seed silver");
                    listingId = MarketplaceStore.Post(seller, Steel, 20, 100, "public", 0, out string why);
                    if (listingId == 0) throw new InvalidOperationException("post: " + why);
                    Ledger before = Measure(buyer, seller, listingId);

                    bool ledgerDown = false, bought;
                    using (Persistence.JsonFileStore.FailWritesForTest(p => ledgerDown && p == Persistence.KmhDataPaths.TransactionLedgerFile ? "injected: disk full" : null))
                    {
                        MarketplaceStore.AtBuyPhaseForTest = p => { if (p == "approved") ledgerDown = true; };
                        try { bought = MarketplaceStore.Buy(buyer, listingId, 8, out _, out _, out _, "op-" + Guid.NewGuid().ToString("N")); }
                        finally { MarketplaceStore.AtBuyPhaseForTest = null; }
                    }
                    KmhTransactionRepository.LoadFromDisk();
                    KmhTransactionRepository.RecoverOnBoot();
                    MarketplaceStore.RecoverPendingReserves();

                    Ledger after = Measure(buyer, seller, listingId);
                    bool ok = !bought && after.TotalSilver == before.TotalSilver && after.TotalItems == before.TotalItems && after.BuyerItems == 0;
                    r.Add((name, ok, ok ? "refused, and the restart put both sides back exactly"
                                        : $"bought={bought} | BEFORE {before} -> AFTER {after}"
                                          + (after.TotalSilver > before.TotalSilver || after.TotalItems > before.TotalItems ? " - PAID AND REFUNDED" : "")));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    MarketplaceStore.AtBuyPhaseForTest = null;
                    if (listingId != 0) MarketplaceStore.Cancel(seller, listingId);
                    TreasuryStore.PurgeOwnerForTest(seller);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                    Recovery.RecoveryStore.ClearUser(seller);
                    Recovery.RecoveryStore.ClearUser(buyer);
                }
            }

            BeforeRemoval("post-listed",     "after a listing is saved, before its post record is closed", crashPost: true);
            BeforeRemoval("cancel-recorded", "after a cancel is recorded, before the listing is removed", crashPost: false);

            {
                const string name = "House pool: a replayed credit lands once, however many credits came after the window filled";
                const int credits = 12;
                long before = MarketplaceStore.HousePoolBalance(), landed = 0;
                int window = MarketplaceStore.CreditMarkerWindow;
                try
                {
                    string run = Guid.NewGuid().ToString("N").Substring(0, 8);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    MarketplaceStore.CreditMarkerWindow = 8;
                    // Past the window, so trimming has begun; a wrong trim drops the newest marker on the spot.
                    for (int i = 0; i < credits; i++) MarketplaceStore.TryCreditHousePoolOnce($"selftest-hp-{run}-{i}", 1, "selftest");
                    long filled = MarketplaceStore.HousePoolBalance();
                    // Boot recovery replays the newest credits, after a crash between each credit and its row.
                    MarketplaceStore.TryCreditHousePoolOnce($"selftest-hp-{run}-{credits - 1}", 1, "selftest");
                    MarketplaceStore.TryCreditHousePoolOnce($"selftest-hp-{run}-{credits - 2}", 1, "selftest");
                    landed = MarketplaceStore.HousePoolBalance() - before;
                    bool persisted = System.IO.File.ReadAllText(Persistence.KmhDataPaths.MarketplaceFile).Contains($"\"selftest-hp-{run}-{credits - 1}\"");
                    bool ok = filled - before == credits && landed == credits && persisted;
                    r.Add((name, ok, ok ? $"{credits} credited, replays refused, newest marker on disk ({sw.ElapsedMilliseconds} ms)"
                                        : $"credited {filled - before} of {credits}, after replays {landed}, newestOnDisk={persisted}"
                                          + (landed > credits ? " - THE POOL WAS PAID TWICE" : "")));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    MarketplaceStore.CreditMarkerWindow = window;
                    if (landed > 0) MarketplaceStore.TryDebitHousePool(landed, "selftest credits removed");
                }
            }

            // Rounded to nearest, a 1.499-silver unit bought one at a time would cost 1 each: a third off the asking price.
            {
                const string name = "Marketplace: a fractional unit price is charged rounded up, and what the buyer pays is what the sale splits";
                string seller = User("s"), buyer = User("b");
                long poolBefore = MarketplaceStore.HousePoolBalance();
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 10, "selftest seed")) { r.Add((name, false, "seed goods")); }
                    else if (!TreasuryStore.DepositSilver(buyer, 100, "selftest seed")) { r.Add((name, false, "seed silver")); }
                    else
                    {
                        long listingId = MarketplaceStore.Post(seller, Steel, 10, 1, "public", 0, out string why, unitPriceMilli: 1499);
                        if (listingId == 0) r.Add((name, false, "post: " + why));
                        else
                        {
                            long sellerBefore = TreasuryStore.GetPersonalSilver(seller);
                            bool one = MarketplaceStore.Buy(buyer, listingId, 1, out _, out int got1, out int paid1);
                            bool three = MarketplaceStore.Buy(buyer, listingId, 3, out _, out int got3, out int paid3);
                            long buyerPaid = 100 - TreasuryStore.GetPersonalSilver(buyer);
                            long sellerGot = TreasuryStore.GetPersonalSilver(seller) - sellerBefore;
                            long houseGot = MarketplaceStore.HousePoolBalance() - poolBefore;
                            bool ok = one && three && got1 == 1 && paid1 == 2 && got3 == 3 && paid3 == 5
                                   && buyerPaid == 7 && sellerGot + houseGot == buyerPaid;
                            r.Add((name, ok, $"1 unit paid {paid1} (want 2), 3 units paid {paid3} (want 5); buyer -{buyerPaid}, seller +{sellerGot}, house +{houseGot}"));
                        }
                    }
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    long poolGain = MarketplaceStore.HousePoolBalance() - poolBefore;
                    if (poolGain > 0) MarketplaceStore.TryDebitHousePool(poolGain, "selftest tax removed");
                    MarketplaceStore.PurgeSeller(seller);
                    TreasuryStore.PurgeOwnerForTest(seller);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                }
            }

            {
                const string name = "Marketplace: a taxed buy writes the file twice, its house credit carrying the cleared reservation; an untaxed one still clears it on disk";
                string seller = User("s"), buyer = User("b");
                long poolBefore = MarketplaceStore.HousePoolBalance();
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 10, "selftest seed")) throw new InvalidOperationException("seed goods");
                    if (!TreasuryStore.DepositSilver(buyer, 5000, "selftest seed")) throw new InvalidOperationException("seed silver");
                    long dear = MarketplaceStore.Post(seller, Steel, 5, 200, "public", 0, out string why1);
                    long cheap = MarketplaceStore.Post(seller, Steel, 5, 1, "public", 0, out string why2);
                    if (dear == 0 || cheap == 0) throw new InvalidOperationException("post: " + why1 + " " + why2);

                    long pool0 = MarketplaceStore.HousePoolBalance(), w0 = MarketWrites();
                    bool taxed = MarketplaceStore.Buy(buyer, dear, 1, out _, out _, out _);
                    long taxedWrites = MarketWrites() - w0;
                    bool taxPaid = MarketplaceStore.HousePoolBalance() > pool0;
                    int notesAfterTaxed = NotesOnDisk();

                    long pool1 = MarketplaceStore.HousePoolBalance(), w1 = MarketWrites();
                    bool untaxed = MarketplaceStore.Buy(buyer, cheap, 1, out _, out _, out _);
                    long untaxedWrites = MarketWrites() - w1;
                    bool noTax = MarketplaceStore.HousePoolBalance() == pool1;
                    int notesAfterUntaxed = NotesOnDisk();

                    bool ok = taxed && taxPaid && taxedWrites == 2 && notesAfterTaxed == 0
                           && untaxed && noTax && untaxedWrites == 2 && notesAfterUntaxed == 0;
                    r.Add((name, ok, $"taxed: bought={taxed} tax={taxPaid} writes={taxedWrites} notes={notesAfterTaxed}; "
                                   + $"untaxed: bought={untaxed} noTax={noTax} writes={untaxedWrites} notes={notesAfterUntaxed}"));
                }
                catch (Exception ex) { r.Add((name, false, "threw: " + ex.Message)); }
                finally
                {
                    long poolGain = MarketplaceStore.HousePoolBalance() - poolBefore;
                    if (poolGain > 0) MarketplaceStore.TryDebitHousePool(poolGain, "selftest tax removed");
                    MarketplaceStore.PurgeSeller(seller);
                    TreasuryStore.PurgeOwnerForTest(seller);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                }
            }

            StackPurchases(r);
            ReplayReserveRefund(r, saved: false);
            ReplayReserveRefund(r, saved: true);
            return r;
        }

        private static Items.KmhThingPayload SavedWood(int i) => new Items.KmhThingPayload
        {
            DefName = "WoodLog", DisplayLabel = "Wood", StackCount = 75, Splittable = true,
            HitPoints = 123, MaxHitPoints = 150, Fidelity = Items.KmhThingPayload.FidelityFull,
            ScribeXml = $"<kmhthing><t><def>WoodLog</def><id>WoodLog{i}</id><pos>({i}, 0, 2)</pos>"
                + "<health>123</health><stackCount>75</stackCount></t></kmhthing>"
        };

        // A second interruption can leave both the seller's credit and the original reserve on disk.
        private static void ReplayReserveRefund(List<(string, bool, string)> r, bool saved)
        {
            string name = $"Marketplace restart: interrupted {(saved ? "saved wood" : "compact steel")} refund lands once";
            string seller = User("s"), buyer = User("b");
            int Units(string user) => saved ? Items.KmhPayloadEscrow.TotalUnits(TreasuryStore.StoredPayloadsForTest(user)) : ItemsOf(user);
            void Interrupt(string phase, Action action)
            {
                var cut = new Diagnostics.KmhSelfTestResult.CrashPoint(phase);
                MarketplaceStore.AtBuyPhaseForTest = cut.At;
                try { action(); }
                catch (OperationCanceledException) when (cut.Fired) { }
                finally { MarketplaceStore.AtBuyPhaseForTest = null; }
                if (!cut.Fired) throw new InvalidOperationException("did not reach " + phase);
            }
            void Reload()
            {
                TreasuryStore.LoadFromDisk();
                MarketplaceStore.LoadFromDisk();
                KmhTransactionRepository.LoadFromDisk();
                KmhTransactionRepository.RecoverOnBoot();
            }
            try
            {
                long id;
                string why;
                if (saved)
                {
                    var lots = new List<Items.KmhThingPayload> { SavedWood(1), SavedWood(2) };
                    if (TreasuryStore.DepositPayloads(seller, lots) != 150) throw new InvalidOperationException("seed wood");
                    id = MarketplaceStore.PostPayload(seller, lots[0].Fingerprint, 150, 10, "public", 0, out why);
                }
                else
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 150, "selftest")) throw new InvalidOperationException("seed steel");
                    id = MarketplaceStore.Post(seller, Steel, 150, 10, "public", 0, out why);
                }
                if (id == 0) throw new InvalidOperationException(why);
                if (!TreasuryStore.DepositSilver(buyer, 1000, "selftest")) throw new InvalidOperationException("seed silver");
                Interrupt("reserved", () => MarketplaceStore.Buy(buyer, id, 76, out _, out _, out _));
                Reload();
                Interrupt("reserve-refunded", MarketplaceStore.RecoverPendingReserves);
                Reload();
                int first = Units(seller), pending = NotesOnDisk();
                MarketplaceStore.RecoverPendingReserves();
                int replay = Units(seller), listed = ItemsInListing(seller, id);
                bool ok = first == 76 && pending == 1 && replay == 76 && listed == 74 && NotesOnDisk() == 0
                    && Units(buyer) == 0 && TreasuryStore.GetPersonalSilver(buyer) == 1000
                    && MarketplaceStore.Cancel(seller, id) && Units(seller) == 150;
                r.Add((name, ok, $"first={first} pending={pending} replay={replay} listed={listed} final={Units(seller)}"));
            }
            catch (Exception ex) { r.Add((name, false, ex.Message)); }
            finally
            {
                if (MarketplaceStore.DropPendingReservesFor(seller) > 0) MarketplaceStore.SaveToDisk();
                MarketplaceStore.PurgeSeller(seller);
                TreasuryStore.PurgeOwnerForTest(seller);
                TreasuryStore.PurgeOwnerForTest(buyer);
            }
        }

        // Exercise the public listing and real escrow. The displayed 375 is backed by five saved Things.
        private static void StackPurchases(List<(string, bool, string)> r)
        {
            string seller = User("s"), buyer = User("b"), other = User("o");
            long pool = MarketplaceStore.HousePoolBalance();
            try
            {
                var lots = new List<Items.KmhThingPayload>();
                for (int i = 1; i <= 5; i++) lots.Add(SavedWood(i));
                if (TreasuryStore.DepositPayloads(seller, lots) != 375 || !TreasuryStore.DepositSilver(buyer, 5000, "selftest"))
                    throw new InvalidOperationException("seed wood and silver");
                var row = TreasuryStore.GetSnapshotFor(seller).ItemPayloads;
                if (row.Count != 1 || row[0].StackCount != 375) throw new InvalidOperationException("expected one 375-unit row");
                long id = MarketplaceStore.PostPayload(seller, row[0].Fingerprint, 375, 10, "public", 0, out string why, 10_125);
                if (id == 0) throw new InvalidOperationException(why);

                string op = Guid.NewGuid().ToString("N");
                bool sold = MarketplaceStore.Buy(buyer, id, 76, out string paidTo, out int qty, out int paid, op);
                bool replayed = MarketplaceStore.Buy(buyer, id, 76, out _, out _, out _, op);
                var seen = MarketplaceStore.BuildSnapshot(other).Listings.Find(l => l.Id == id);
                var received = TreasuryStore.StoredPayloadsForTest(buyer);
                // 76 x 10.125 = 769.5 silver, rounded up once for the entire purchase.
                r.Add(("Marketplace: buy 76 of 375 once, charge 770 and leave 299 for another buyer",
                    sold && !replayed && paidTo == seller && qty == 76 && paid == 770
                    && TreasuryStore.GetPersonalSilver(buyer) == 4230 && seen?.RemainingQty == 299
                    && seen.OriginalQty == 375 && seen.EscrowPayloads == null && received.Count == 2
                    && received[0].StackCount == 75 && received[1].StackCount == 1,
                    $"sold={sold} replayed={replayed} qty={qty} paid={paid} remaining={seen?.RemainingQty}"));

                // The unfunded buyer cannot take the outstanding units. A cancel returns only those still for sale.
                bool refused = !MarketplaceStore.Buy(other, id, 76, out _, out int failedQty, out int failedCost);
                int remaining = ItemsInListing(seller, id);
                bool cancelled = MarketplaceStore.Cancel(seller, id) && !MarketplaceStore.Cancel(seller, id);
                var returned = TreasuryStore.StoredPayloadsForTest(seller);
                bool intact = true;
                foreach (var original in lots)
                {
                    int units = 0;
                    foreach (var part in received.Concat(returned))
                    {
                        if (part.Fingerprint != original.Fingerprint) continue;
                        units += part.StackCount;
                        intact &= part.ScribeXml == original.ScribeXml && part.HitPoints == 123 && part.MaxHitPoints == 150;
                    }
                    intact &= units == 75;
                }
                r.Add(("Marketplace: failed partial purchase and cancellation preserve all five original stacks",
                    refused && failedQty == 0 && failedCost == 0 && remaining == 299 && cancelled && !MarketplaceStore.Exists(id)
                    && TreasuryStore.StoredPayloadsForTest(other).Count == 0 && Items.KmhPayloadEscrow.TotalUnits(returned) == 299
                    && intact, $"refused={refused} remaining={remaining} cancelled={cancelled} intact={intact}"));

                var atomic = new Items.KmhThingPayload
                {
                    DefName = "Wastepack", StackCount = 5, Fidelity = Items.KmhThingPayload.FidelityFull,
                    ScribeXml = "<kmhthing><t><def>Wastepack</def><stackCount>5</stackCount><dissolveTicks>12</dissolveTicks></t></kmhthing>"
                };
                if (!TreasuryStore.DepositPayload(seller, atomic)) throw new InvalidOperationException("seed atomic lot");
                long lot = MarketplaceStore.PostPayload(seller, atomic.Fingerprint, 5, 10, "public", 0, out why);
                if (lot == 0) throw new InvalidOperationException(why);
                bool partial = MarketplaceStore.Buy(buyer, lot, 3, out _, out int partialQty, out int partialCost);
                bool unchanged = ItemsInListing(seller, lot) == 5 && TreasuryStore.GetPersonalSilver(buyer) == 4230;
                bool whole = MarketplaceStore.Buy(buyer, lot, 5, out _, out int wholeQty, out int wholeCost);
                r.Add(("Marketplace: an atomic saved lot sells whole and cannot be divided or billed in part",
                    !partial && partialQty == 0 && partialCost == 0 && unchanged && whole && wholeQty == 5 && wholeCost == 50
                    && !MarketplaceStore.Exists(lot) && TreasuryStore.GetPersonalSilver(buyer) == 4180
                    && TreasuryStore.StoredPayloadsForTest(buyer).Exists(p => p.ScribeXml == atomic.ScribeXml && p.StackCount == 5),
                    $"partial={partial} unchanged={unchanged} whole={whole} units={wholeQty} paid={wholeCost}"));
            }
            catch (Exception ex) { r.Add(("Marketplace: saved stack purchase", false, ex.Message)); }
            finally
            {
                long gain = MarketplaceStore.HousePoolBalance() - pool;
                if (gain > 0) MarketplaceStore.TryDebitHousePool(gain, "selftest tax removed");
                MarketplaceStore.PurgeSeller(seller);
                foreach (string user in new[] { seller, buyer, other })
                {
                    TreasuryStore.PurgeOwnerForTest(user);
                    Recovery.RecoveryStore.ClearUser(user);
                }
            }
        }

        private static long MarketWrites()
        {
            foreach (Persistence.JsonFileStore.StoreStats s in Persistence.JsonFileStore.StatsSnapshot())
                if (string.Equals(s.File, System.IO.Path.GetFileName(Persistence.KmhDataPaths.MarketplaceFile), StringComparison.OrdinalIgnoreCase))
                    return System.Threading.Interlocked.Read(ref s.Saves);
            return 0;
        }

        private static int NotesOnDisk()
        {
            var file = Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(Persistence.KmhDataPaths.MarketplaceFile));
            return (file["PendingReserves"] as Newtonsoft.Json.Linq.JArray)?.Count ?? -1;
        }
    }
}
