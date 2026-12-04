using System;
using System.Collections.Generic;
using KMHServerAddon.Features.Treasury;
using KMHServerAddon.Transactions;

namespace KMHServerAddon.Features.Auctions
{
    // Every auction delivery precedes the Settle closing its row, so this tests how recovery treats a row left open.
    internal static class KmhAuctionRestartSelfTest
    {
        private const string Steel = "Steel";
        private static string User(string tag) => $"selftest_ar{tag}_" + Guid.NewGuid().ToString("N").Substring(0, 8);

        private struct Ledger
        {
            public long SellerSilver, BuyerSilver, HousePool, HeldSilver, AuctionSilver;
            public int SellerItems, BuyerItems, HeldItems, AuctionItems;
            public long TotalSilver => SellerSilver + BuyerSilver + HousePool + HeldSilver + AuctionSilver;
            public int TotalItems => SellerItems + BuyerItems + HeldItems + AuctionItems;
            public override string ToString()
                => $"silver(seller {SellerSilver} buyer {BuyerSilver} house {HousePool} held {HeldSilver} "
                 + $"auction {AuctionSilver} = {TotalSilver}) "
                 + $"items(seller {SellerItems} buyer {BuyerItems} held {HeldItems} auction {AuctionItems} = {TotalItems})";
        }

        // The auction holds the goods and standing bid; omitting them makes a conserved settlement look like minting.
        private static void AddAuctionEscrow(ref Ledger g, long auctionId)
        {
            foreach (Dto.AuctionDto a in AuctionStore.AllForAdmin())
            {
                if (a.Id != auctionId) continue;
                g.AuctionItems += a.EscrowPayloads != null && a.EscrowPayloads.Count > 0
                    ? Items.KmhPayloadEscrow.TotalUnits(a.EscrowPayloads) : a.Qty;
                if (!string.IsNullOrEmpty(a.HighBidder)) g.AuctionSilver += a.CurrentBid;
            }
        }

        private static int ItemsOf(string user) => TreasuryStore.UnitsOfForTest(user, Steel);

        private static void AddHolds(ref Ledger g, string user)
        {
            (long silver, int items) = Recovery.RecoveryStore.HeldTotalsForTest(user);
            g.HeldSilver += silver; g.HeldItems += items;
        }

        private static Ledger Measure(string seller, string buyer, long auctionId)
        {
            var g = new Ledger
            {
                SellerSilver = TreasuryStore.GetPersonalSilver(seller),
                BuyerSilver = TreasuryStore.GetPersonalSilver(buyer),
                HousePool = Marketplace.MarketplaceStore.HousePoolBalance(),
                SellerItems = ItemsOf(seller),
                BuyerItems = ItemsOf(buyer),
            };
            AddHolds(ref g, seller);
            AddHolds(ref g, buyer);
            AddAuctionEscrow(ref g, auctionId);
            return g;
        }

        // Value in flight is still value, as long as some open row names it.
        private static (long Silver, int Items) OwedByLedger(string seller, string buyer)
            => KmhTransactionRepository.OwedToForTest(seller, buyer, Steel);

        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();

            {
                const string name = "Auction: a malformed lot whose seller is empty, not null, still settles instead of waiting for ever";
                long id = long.MaxValue - Math.Abs(Guid.NewGuid().GetHashCode());
                var byId = (Dictionary<long, Dto.AuctionDto>)typeof(AuctionStore)
                    .GetField("_byId", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null);
                try
                {
                    lock (typeof(AuctionStore).GetField("_lock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null))
                        byId[id] = new Dto.AuctionDto { Id = id, SellerUsername = "", HighBidder = "", ItemDefName = "Steel", Qty = 0 };
                    AuctionStore.SettleOutcome o = AuctionStore.SettleNow(id);
                    bool gone;
                    lock (typeof(AuctionStore).GetField("_lock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null))
                        gone = !byId.ContainsKey(id);
                    r.Add((name, o.Done && gone, $"settled={o.Done} removed={gone}"));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
            }

            (bool ok, string detail) AtPhase(string phase, bool withBid, bool cancelInstead)
            {
                string seller = User("s"), buyer = User("b");
                long id = 0;
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 10, "selftest seed")) return (false, "seed goods");
                    if (!TreasuryStore.DepositSilver(buyer, 5000, "selftest seed")) return (false, "seed silver");
                    (long posted, string why) = AuctionStore.Post(seller, Steel, "", 0, 10, 100, 0, 0, 1, "public");
                    id = posted;
                    if (id == 0) return (false, "post: " + why);

                    Ledger before = Measure(seller, buyer, id);
                    if (withBid && !AuctionStore.Bid(buyer, id, 400).Ok) return (false, "bid refused");

                    var cut = new Diagnostics.KmhSelfTestResult.CrashPoint(phase);
                    AuctionStore.AtValuePhaseForTest = cut.At;
                    try
                    {
                        if (cancelInstead) AuctionStore.Cancel(seller, id);
                        else AuctionStore.SettleNow(id);
                    }
                    catch (OperationCanceledException) { }
                    finally { AuctionStore.AtValuePhaseForTest = null; }
                    if (!cut.Fired) return (false, $"the settle never reached '{phase}', so nothing was interrupted");

                    KmhTransactionRepository.RecoverOnBoot();

                    Ledger after = Measure(seller, buyer, id);
                    (long owedSilver, int owedItems) = OwedByLedger(seller, buyer);
                    long silverDelta = after.TotalSilver - before.TotalSilver;
                    int itemsDelta = after.TotalItems - before.TotalItems;

                    bool noSilverMinted = silverDelta <= 0;
                    bool noItemsMinted = itemsDelta <= 0;
                    bool silverAccounted = -silverDelta <= owedSilver;
                    bool itemsAccounted = -itemsDelta <= owedItems;

                    bool ok = noSilverMinted && noItemsMinted && silverAccounted && itemsAccounted;
                    return (ok, ok
                        ? $"silver {silverDelta:+#;-#;0}, items {itemsDelta:+#;-#;0}, ledger owes {owedSilver}/{owedItems}"
                        : $"BEFORE {before} -> AFTER {after} | ledger owes {owedSilver} silver, {owedItems} item(s)"
                          + (noSilverMinted ? "" : $" | SILVER MINTED {silverDelta:+#;-#;0}")
                          + (noItemsMinted ? "" : $" | ITEMS MINTED {itemsDelta:+#;-#;0}")
                          + (silverAccounted ? "" : $" | {-silverDelta} SILVER LOST, NOTHING OWES IT")
                          + (itemsAccounted ? "" : $" | {-itemsDelta} ITEM(S) LOST, NOTHING OWES THEM"));
                }
                finally
                {
                    AuctionStore.AtValuePhaseForTest = null;
                    if (id != 0) AuctionStore.Cancel(seller, id);
                    TreasuryStore.PurgeOwnerForTest(seller);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                    Recovery.RecoveryStore.ClearUser(seller);
                    Recovery.RecoveryStore.ClearUser(buyer);
                }
            }

            void Phase(string phase, string what, bool withBid, bool cancelInstead = false)
            {
                string name = $"Auction restart: a crash {what} conserves value";
                try { (bool ok, string detail) = AtPhase(phase, withBid, cancelInstead); r.Add((name, ok, detail)); }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
            }

            Phase("goods-delivered",  "after the winner is given the goods, before the row is closed", withBid: true);
            Phase("payout-paid",     "after the seller is paid, before the row is closed",             withBid: true);
            Phase("unsold-returned", "after an unsold lot goes back, before the row is closed",        withBid: false);
            Phase("cancel-returned", "after a cancelled lot goes back, before the row is closed",      withBid: false, cancelInstead: true);

            {
                // Only the rows outlive a crash once the lot leaves disk, so they must name the taxes the buyer already paid.
                const string name = "Auction restart: a crash after a sold lot leaves disk still pays its house and guild sale tax, once";
                string seller = User("s"), buyer = User("b"), guild = "SelftestAuctionTax" + Guid.NewGuid().ToString("N").Substring(0, 6);
                long id = 0;
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 10, "selftest seed") || !TreasuryStore.DepositSilver(buyer, 5000, "selftest seed")
                        || !Guilds.GuildStore.CreateGuildAndJoinAsAdmin(seller, guild, out string why)
                        || !Guilds.GuildStore.SaveSettings(seller, new Guilds.Dto.GuildSettingsDto { MarketplaceSaleTaxPercent = 20 }, out why))
                        throw new InvalidOperationException("seed");
                    (id, why) = AuctionStore.Post(seller, Steel, "", 0, 10, 100, 0, 0, 1, "public");
                    if (id == 0 || !AuctionStore.Bid(buyer, id, 400).Ok) throw new InvalidOperationException("post or bid: " + why);
                    Economy.SaleSplit want = Economy.SaleSplit.Compute(seller, Steel, 400, demandDrift: false, worldPayoutEvents: false);
                    long pool0 = Marketplace.MarketplaceStore.HousePoolBalance(), guild0 = TreasuryStore.GetGuildSilver(guild);
                    var cut = new Diagnostics.KmhSelfTestResult.CrashPoint("removed");
                    AuctionStore.AtValuePhaseForTest = cut.At;
                    try { AuctionStore.SettleNow(id); }
                    catch (OperationCanceledException) { }
                    finally { AuctionStore.AtValuePhaseForTest = null; }
                    KmhTransactionRepository.RecoverOnBoot();
                    KmhTransactionRepository.RecoverOnBoot();
                    long house = Marketplace.MarketplaceStore.HousePoolBalance() - pool0, guildTax = TreasuryStore.GetGuildSilver(guild) - guild0;
                    long paid = TreasuryStore.GetPersonalSilver(seller);
                    bool ok = cut.Fired && want.ServerTax > 0 && want.GuildTax > 0 && house == want.ServerTax && guildTax == want.GuildTax
                           && paid == want.SellerPayout && ItemsOf(buyer) == 10 && !AuctionStore.Exists(id);
                    r.Add((name, ok, $"crashed={cut.Fired} house tax {house}/{want.ServerTax}, guild tax {guildTax}/{want.GuildTax}, " +
                                     $"seller {paid}/{want.SellerPayout}, winner's steel {ItemsOf(buyer)}/10"));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    AuctionStore.AtValuePhaseForTest = null;
                    if (id != 0 && AuctionStore.Exists(id)) AuctionStore.Cancel(seller, id);
                    Guilds.GuildStore.Leave(seller, out _);
                    foreach (string u in new[] { seller, buyer, guild })
                    { TreasuryStore.PurgeOwnerForTest(u); Recovery.RecoveryStore.ClearUser(u); }
                }
            }

            // A tax leg whose write failed is parked in Recovery; the boot replay of its row must leave it there, once.
            foreach (bool diskBack in new[] { false, true })
            {
                string name = "Auction restart: sale tax parked in Recovery before a crash is not parked again or also paid by boot ("
                            + (diskBack ? "disk back" : "disk still failing") + ")";
                string seller = User("s"), buyer = User("b"), guild = "SelftestAuctionPark" + Guid.NewGuid().ToString("N").Substring(0, 6);
                long id = 0;
                (long House, long Guild) Held()
                {
                    long h = 0, g = 0;
                    foreach (Recovery.Dto.RecoveryRecord rec in Recovery.RecoveryStore.ForUser(seller))
                        if (Recovery.RecoveryStore.IsHouseTax(rec)) h += rec.Silver;
                        else if (Recovery.RecoveryStore.IsSaleTax(rec)) g += rec.Silver;
                    return (h, g);
                }
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 10, "selftest seed") || !TreasuryStore.DepositSilver(buyer, 5000, "selftest seed")
                        || !Guilds.GuildStore.CreateGuildAndJoinAsAdmin(seller, guild, out string why)
                        || !Guilds.GuildStore.SaveSettings(seller, new Guilds.Dto.GuildSettingsDto { MarketplaceSaleTaxPercent = 20 }, out why)
                        || !TreasuryStore.DepositGuildSilver(guild, 1, seller, "selftest seed"))
                        throw new InvalidOperationException("seed");
                    (id, why) = AuctionStore.Post(seller, Steel, "", 0, 10, 100, 0, 0, 1, "public");
                    if (id == 0 || !AuctionStore.Bid(buyer, id, 400).Ok) throw new InvalidOperationException("post or bid: " + why);
                    Economy.SaleSplit want = Economy.SaleSplit.Compute(seller, Steel, 400, demandDrift: false, worldPayoutEvents: false);
                    long pool0 = Marketplace.MarketplaceStore.HousePoolBalance(), guild0 = TreasuryStore.GetGuildSilver(guild);
                    string guildFile = TreasuryVaultFiles.FileFor(guild);
                    var cut = new Diagnostics.KmhSelfTestResult.CrashPoint("goods-delivered");
                    (long House, long Guild) parked;
                    using (Persistence.JsonFileStore.FailWritesForTest(p => p == Persistence.KmhDataPaths.MarketplaceFile
                               || p.EndsWith(guildFile, StringComparison.OrdinalIgnoreCase) ? "injected: disk full" : null))
                    {
                        AuctionStore.AtValuePhaseForTest = cut.At;
                        try { AuctionStore.SettleNow(id); }
                        catch (OperationCanceledException) { }
                        finally { AuctionStore.AtValuePhaseForTest = null; }
                        parked = Held();
                        if (!diskBack) { KmhTransactionRepository.RecoverPendingForTest(seller); KmhTransactionRepository.RecoverPendingForTest(buyer); }
                    }
                    if (diskBack) { KmhTransactionRepository.RecoverPendingForTest(seller); KmhTransactionRepository.RecoverPendingForTest(buyer); }
                    (long heldHouse, long heldGuild) = Held();
                    long house = Marketplace.MarketplaceStore.HousePoolBalance() - pool0, guildTax = TreasuryStore.GetGuildSilver(guild) - guild0;
                    bool reached = cut.Fired && want.ServerTax > 0 && want.GuildTax > 0 && parked.House == want.ServerTax && parked.Guild == want.GuildTax;
                    bool ok = reached && house + heldHouse == want.ServerTax && guildTax + heldGuild == want.GuildTax;
                    r.Add((name, ok, $"crashed={cut.Fired} parked live {parked.House}/{parked.Guild}; house tax paid {house} + held {heldHouse} of {want.ServerTax}, "
                                   + $"guild tax paid {guildTax} + held {heldGuild} of {want.GuildTax}"
                                   + (house + heldHouse > want.ServerTax || guildTax + heldGuild > want.GuildTax ? " - TAX OWED TWICE" : "")));
                    if (house > 0) Marketplace.MarketplaceStore.TryDebitHousePoolOnce("selftest-park-back-" + seller, house, "selftest");
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    AuctionStore.AtValuePhaseForTest = null;
                    if (id != 0 && AuctionStore.Exists(id)) AuctionStore.Cancel(seller, id);
                    Guilds.GuildStore.Leave(seller, out _);
                    foreach (string u in new[] { seller, buyer, guild })
                    { TreasuryStore.PurgeOwnerForTest(u); Recovery.RecoveryStore.ClearUser(u); }
                }
            }

            foreach (string phase in new[] { "outbid-recorded", "bid-saved", "outbid-refunded" })
            {
                string name = $"Auction restart: a crash at '{phase}' while one bid displaces another refunds the displaced bidder exactly once";
                string seller = User("s"), first = User("a"), second = User("b");
                long id = 0;
                long Held(string u)
                {
                    long n = 0;
                    foreach (Recovery.Dto.RecoveryRecord rec in Recovery.RecoveryStore.ForUser(u))
                        if (rec != null && rec.Status != "resolved" && rec.Kind == "silver") n += rec.Silver;
                    return n;
                }
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 10, "selftest seed") || !TreasuryStore.DepositSilver(first, 5000, "selftest seed")
                        || !TreasuryStore.DepositSilver(second, 5000, "selftest seed")) throw new InvalidOperationException("seed");
                    (long posted, string why) = AuctionStore.Post(seller, Steel, "", 0, 10, 100, 0, 0, 1, "public");
                    id = posted;
                    if (id == 0) throw new InvalidOperationException("post: " + why);
                    if (!AuctionStore.Bid(first, id, 400).Ok) throw new InvalidOperationException("first bid refused");
                    bool crashed = false;
                    AuctionStore.AtValuePhaseForTest = p => { if (p == phase) { crashed = true; throw new OperationCanceledException("selftest: died at " + p); } };
                    try { AuctionStore.Bid(second, id, 500); }
                    catch (OperationCanceledException) { }
                    finally { AuctionStore.AtValuePhaseForTest = null; }
                    KmhTransactionRepository.RecoverOnBoot();
                    KmhTransactionRepository.RecoverOnBoot();
                    long a = TreasuryStore.GetPersonalSilver(first) + Held(first), b = TreasuryStore.GetPersonalSilver(second) + Held(second);
                    bool secondLeads = AuctionStore.HighBidderIs(id, second), firstLeads = AuctionStore.HighBidderIs(id, first);
                    bool ok = crashed && (secondLeads ? a == 5000 && b == 4500 : firstLeads && a == 4600 && b == 5000);
                    r.Add((name, ok, $"crashed={crashed} leader={(secondLeads ? "second" : firstLeads ? "first" : "nobody")} first={a} second={b}"
                                   + (a > 5000 ? " - DISPLACED BID REFUNDED TWICE" : "")));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    AuctionStore.AtValuePhaseForTest = null;
                    if (id != 0 && AuctionStore.Exists(id)) AuctionStore.Cancel(seller, id);
                    foreach (string u in new[] { seller, first, second })
                    { TreasuryStore.PurgeOwnerForTest(u); Recovery.RecoveryStore.ClearUser(u); }
                }
            }

            {
                const string name = "Auction restart: a crash after raising your own bid hands back the bid it replaced";
                string seller = User("s"), buyer = User("b");
                long id = 0;
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 10, "selftest seed") || !TreasuryStore.DepositSilver(buyer, 5000, "selftest seed"))
                        throw new InvalidOperationException("seed");
                    (long posted, string why) = AuctionStore.Post(seller, Steel, "", 0, 10, 100, 0, 0, 1, "public");
                    id = posted;
                    if (id == 0) throw new InvalidOperationException("post: " + why);
                    if (!AuctionStore.Bid(buyer, id, 400).Ok) throw new InvalidOperationException("first bid refused");
                    var cut = new Diagnostics.KmhSelfTestResult.CrashPoint("bid-saved");
                    AuctionStore.AtValuePhaseForTest = cut.At;
                    try { AuctionStore.Bid(buyer, id, 1000); }
                    catch (OperationCanceledException) { }
                    finally { AuctionStore.AtValuePhaseForTest = null; }
                    KmhTransactionRepository.RecoverOnBoot();
                    long vault = TreasuryStore.GetPersonalSilver(buyer);
                    bool ok = cut.Fired && vault == 4000 && AuctionStore.HighBidderIs(id, buyer);
                    r.Add((name, ok, ok ? "the 400 bid came back, the 1000 bid leads" : $"vault {vault} (expected 4000 with 1000 escrowed)"
                                          + (vault < 4000 ? $" - {4000 - vault} SILVER LOST" : "")));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    AuctionStore.AtValuePhaseForTest = null;
                    if (id != 0 && AuctionStore.Exists(id)) AuctionStore.Cancel(seller, id);
                    TreasuryStore.PurgeOwnerForTest(seller);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                    Recovery.RecoveryStore.ClearUser(seller);
                    Recovery.RecoveryStore.ClearUser(buyer);
                }
            }

            // Rows are durable but the removal is not: once recovery pays them, the auction still on disk must not settle again.
            void BeforeRemoval(string phase, string what, bool withBid, bool cancelInstead)
            {
                string name = $"Auction restart: a crash {what} is settled once";
                string seller = User("s"), buyer = User("b");
                long id = 0;
                try
                {
                    if (!TreasuryStore.DepositItem(seller, Steel, 10, "selftest seed")) { r.Add((name, false, "seed goods")); return; }
                    if (!TreasuryStore.DepositSilver(buyer, 5000, "selftest seed")) { r.Add((name, false, "seed silver")); return; }
                    (long posted, string why) = AuctionStore.Post(seller, Steel, "", 0, 10, 100, 0, 0, 1, "public");
                    id = posted;
                    if (id == 0) { r.Add((name, false, "post: " + why)); return; }
                    Ledger before = Measure(seller, buyer, id);
                    if (withBid && !AuctionStore.Bid(buyer, id, 400).Ok) { r.Add((name, false, "bid refused")); return; }

                    var cut = new Diagnostics.KmhSelfTestResult.CrashPoint(phase);
                    AuctionStore.AtValuePhaseForTest = cut.At;
                    try
                    {
                        if (cancelInstead) AuctionStore.Cancel(seller, id);
                        else AuctionStore.SettleNow(id);
                    }
                    catch (OperationCanceledException) { }
                    finally { AuctionStore.AtValuePhaseForTest = null; }
                    if (!cut.Fired) { r.Add((name, false, $"the settle never reached '{phase}', so nothing was interrupted")); return; }

                    KmhTransactionRepository.RecoverOnBoot();
                    // What runs next: the sweeper settles the ended auction, or the seller cancels again.
                    if (cancelInstead) AuctionStore.Cancel(seller, id);
                    else AuctionStore.SettleNow(id);

                    Ledger after = Measure(seller, buyer, id);
                    long silverDelta = after.TotalSilver - before.TotalSilver;
                    int itemsDelta = after.TotalItems - before.TotalItems;
                    bool ok = silverDelta <= 0 && itemsDelta == 0 && !AuctionStore.Exists(id);
                    r.Add((name, ok, ok ? $"silver {silverDelta:+#;-#;0}, items {itemsDelta:+#;-#;0}, auction closed"
                                        : $"BEFORE {before} -> AFTER {after} open={AuctionStore.Exists(id)}"
                                          + (itemsDelta > 0 ? $" | ITEMS MINTED {itemsDelta:+#;-#;0}" : "")
                                          + (silverDelta > 0 ? $" | SILVER MINTED {silverDelta:+#;-#;0}" : "")));
                }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    AuctionStore.AtValuePhaseForTest = null;
                    if (id != 0 && AuctionStore.Exists(id)) AuctionStore.Cancel(seller, id);
                    TreasuryStore.PurgeOwnerForTest(seller);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                    Recovery.RecoveryStore.ClearUser(seller);
                    Recovery.RecoveryStore.ClearUser(buyer);
                }
            }

            BeforeRemoval("settle-recorded", "after a sale is recorded, before the auction is removed", withBid: true, cancelInstead: false);
            BeforeRemoval("settle-recorded", "after an unsold lot is recorded, before the auction is removed", withBid: false, cancelInstead: false);
            BeforeRemoval("cancel-recorded", "after a cancel is recorded, before the auction is removed", withBid: false, cancelInstead: true);

            return r;
        }
    }
}
