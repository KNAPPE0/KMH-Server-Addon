using System;
using System.Collections.Generic;
using KMHServerAddon.Features.Marketplace.Dto;
using KMHServerAddon.Features.Treasury;
using KMHServerAddon.Items;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Features.Marketplace
{
    internal static class KmhExactPurchaseSelfTest
    {
        private static KmhThingPayload Wood(int i, bool split) => new KmhThingPayload
        {
            DefName = "WoodLog", DisplayLabel = "Wood", StackCount = 75, Splittable = split,
            HitPoints = 137, MaxHitPoints = 150, Fidelity = KmhThingPayload.FidelityFull, Fingerprint = "fp" + i,
            ScribeXml = $"<kmhthing><t><def>WoodLog</def><id>WoodLog{i}</id><health>137</health><stackCount>75</stackCount></t></kmhthing>",
        };

        private static MarketplaceStore.PurchaseQuote Quote(MarketplaceListing listing)
            => MarketplaceHandler.QuoteFrom(KmhEnvelope.ParseForTest(new
            {
                exact_qty = true, expected_price_milli = (long)listing.UnitPriceMilli, expected_def = listing.ItemDefName,
                expected_fingerprint = listing.StateFingerprint, expected_listed_ticks = listing.ListedUtcTicks,
            })).Value;

        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();
            string suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
            string seller = "selftest_eqs_" + suffix, buyer = "selftest_eqb_" + suffix;
            long poolBefore = MarketplaceStore.HousePoolBalance();
            try
            {
                var listing = new MarketplaceListing
                {
                    ItemDefName = "WoodLog", RemainingQty = 150, StateFingerprint = "fp1", UnitPriceMilli = 10000,
                    ListedUtcTicks = DateTime.UtcNow.Ticks, EscrowPayloads = new() { Wood(1, false), Wood(2, false) },
                };
                listing.ExpiresUtcTicks = listing.ListedUtcTicks + 10;
                var shown = MarketplaceStore.CopyForTest(listing);
                var quote = Quote(shown);
                long now = listing.ListedUtcTicks;
                bool valid = quote.Matches(listing, 10000, 75, now) && !quote.Matches(listing, 10000, 76, now)
                    && !quote.Matches(listing, 10000, 75, listing.ExpiresUtcTicks);
                bool wire = shown.QtyStep == 75 && shown.ConditionHp == 137 && shown.ConditionMaxHp == 150
                    && shown.EscrowPayloads == null && listing.QtyStep == 1 && listing.ConditionHp == -1
                    && MarketplaceHandler.QuoteFrom(KmhEnvelope.ParseForTest(new { qty = 76 })) == null;
                r.Add(("Marketplace: atomic steps, expiry and wire-only condition", valid && wire, $"quote={valid}, wire={wire}"));

                var wood = new List<KmhThingPayload> { Wood(1, true), Wood(2, true), Wood(3, true) };
                if (TreasuryStore.DepositPayloads(seller, wood) != 225) throw new InvalidOperationException("seed wood");
                long id = MarketplaceStore.PostPayload(seller, "fp1", 225, 10, "public", 0, out string why);
                if (id == 0) throw new InvalidOperationException(why);
                var snap = MarketplaceStore.BuildSnapshot(buyer);
                shown = snap.Listings.Find(l => l.Id == id);
                bool refused, failedCharge = false;
                MarketplaceStore.AtBuyPhaseForTest = phase => { if (phase == "charge-failed") failedCharge = true; };
                try { refused = !MarketplaceStore.Buy(buyer, id, 76, out _, out _, out _, quote: Quote(shown)); }
                finally { MarketplaceStore.AtBuyPhaseForTest = null; }
                bool cancelled = MarketplaceStore.Cancel(seller, id);
                var returned = TreasuryStore.StoredPayloadsForTest(seller);
                bool restored = returned.Count == 3;
                for (int i = 0; i < returned.Count; i++)
                    restored &= returned[i].StackCount == 75 && returned[i].Fingerprint == "fp" + (i + 1);
                r.Add(("Marketplace: failed charge restores stack order and counts before cancel",
                    snap.ExactQtySupported && shown.QtyStep == 1 && shown.RemainingQty == 225 && refused && failedCharge && cancelled && restored,
                    $"failed charge={failedCharge}, cancelled={cancelled}, stacks={returned.Count}, restored={restored}"));

                if (!TreasuryStore.DepositItem(seller, "Steel", 10, "selftest seed")
                    || !TreasuryStore.DepositSilver(buyer, 100, "selftest seed")) throw new InvalidOperationException("seed steel/silver");
                id = MarketplaceStore.Post(seller, "Steel", 10, 1, "public", 0, out why, unitPriceMilli: 1499);
                if (id == 0) throw new InvalidOperationException(why);
                shown = MarketplaceStore.BuildSnapshot(buyer).Listings.Find(l => l.Id == id);
                quote = Quote(shown);
                bool Rejected(MarketplaceStore.PurchaseQuote q, int n = 3)
                    => !MarketplaceStore.Buy(buyer, id, n, out _, out int got, out int paid, quote: q) && got == 0 && paid == 0;
                var incomplete = MarketplaceHandler.QuoteFrom(KmhEnvelope.ParseForTest(new { exact_qty = true }));
                bool stale = incomplete.HasValue && Rejected(incomplete.Value)
                    && Rejected(quote with { PriceMilli = 1498 }) && Rejected(quote with { Def = "WoodLog" })
                    && Rejected(quote with { Fingerprint = "fp1" }) && Rejected(quote with { ListedTicks = quote.ListedTicks + 1 })
                    && TreasuryStore.GetPersonalSilver(buyer) == 100 && TreasuryStore.UnitsOfForTest(buyer, "Steel") == 0;
                bool exact = MarketplaceStore.Buy(buyer, id, 3, out _, out int got3, out int paid3, quote: quote)
                    && got3 == 3 && paid3 == 5 && Rejected(quote, 8) && TreasuryStore.GetPersonalSilver(buyer) == 95;
                bool legacy = MarketplaceStore.Buy(buyer, id, 8, out _, out int got7, out int paid7) && got7 == 7 && paid7 == 11
                    && TreasuryStore.UnitsOfForTest(buyer, "Steel") == 10 && TreasuryStore.GetPersonalSilver(buyer) == 84;
                r.Add(("Marketplace: exact quote rejects stale identity, price and stock, legacy may fill less",
                    stale && exact && legacy, $"stale={stale}, exact={exact}, legacy={legacy}"));
            }
            catch (Exception ex) { r.Add(("Marketplace: exact order checks", false, ex.Message)); }
            finally
            {
                long poolGain = MarketplaceStore.HousePoolBalance() - poolBefore;
                if (poolGain > 0) MarketplaceStore.TryDebitHousePool(poolGain, "selftest tax removed");
                MarketplaceStore.PurgeSeller(seller);
                TreasuryStore.PurgeOwnerForTest(seller);
                TreasuryStore.PurgeOwnerForTest(buyer);
            }
            return r;
        }
    }
}
