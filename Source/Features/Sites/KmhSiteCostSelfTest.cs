using System.Collections.Generic;

namespace KMHServerAddon.Features.Sites
{
    // An overflowing double-to-int cast reads as int.MinValue, which every later Math.Max treats as the cheaper price.
    internal static class KmhSiteCostSelfTest
    {
        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();

            int ordinary = SiteStore.BuildCost("_selftest", 12f, 10);
            int bigger   = SiteStore.BuildCost("_selftest", 12f, 100);
            r.Add(("Sites: cost rises with amount", bigger > ordinary, $"{ordinary} -> {bigger}"));

            int huge = SiteStore.BuildCost("_selftest", 100f, int.MaxValue);
            r.Add(("Sites: an overflowing amount cannot collapse the cost",
                   huge >= bigger, $"amount=int.MaxValue -> {huge} (vs {bigger} for amount=100)"));

            int negative = SiteStore.BuildCost("_selftest", 100f, -5);
            r.Add(("Sites: a negative amount never yields a negative cost", negative > 0, $"{negative}"));

            r.Add(("Sites: cost is never negative at any scale",
                   SiteStore.BuildCost("_selftest", float.MaxValue, int.MaxValue) > 0,
                   SiteStore.BuildCost("_selftest", float.MaxValue, int.MaxValue).ToString()));

            string unknown = "_kmh_selftest_unpriced_" + System.Guid.NewGuid().ToString("N").Substring(0, 8);
            Dto.SiteBuildQuote unpriced = SiteStore.QuoteBuild("_selftest", unknown, 10, 1f, SiteArchetypes.Quarry, -1);
            r.Add(("Sites: an item with no trusted value is refused, not priced from the client's number",
                   !unpriced.Ok && unpriced.Cost == 0 && !string.IsNullOrEmpty(unpriced.Reason), unpriced.Reason));

            // Above the 500 floor on purpose: at the floor every amount costs the same, so a misprice would still match.
            const float qValue = 500f;
            const int   qAmount = 10;
            // Pinned as the owner would, so the rest exercises the real pricing path; the prior pin comes back after.
            (long priorValue, bool priorPinned) = ItemLabels.ItemLabelCache.ValueInfo("Steel");
            ItemLabels.ItemLabelCache.OwnerSetValue("Steel", (long)qValue);
            try
            {
            Dto.SiteBuildQuote q = SiteStore.QuoteBuild("_selftest", "Steel", qAmount, qValue, SiteArchetypes.Quarry, -1);
            r.Add(("Sites: a trusted value lets the quote price", q.Ok, q.Reason ?? ""));

            bool workerPriced = SiteStore.WorkerListingPrice("Steel") == (int)qValue && SiteStore.WorkerListingPrice(unknown) == 1
                             && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Sites.SiteStore", "RunRewardCycle").Contains("WorkerListingPrice");
            r.Add(("Sites: a worker's auto-listed share is priced at the item's trusted worth, not the owner's price",
                   workerPriced, $"steel={SiteStore.WorkerListingPrice("Steel")} unpriced={SiteStore.WorkerListingPrice(unknown)}"));
            if (q.Ok)
            {
                int charged = SiteStore.BuildCost("_selftest", q.MarketValuePerUnit, q.Amount, q.CostMultiplier);
                r.Add(("Sites: a quote matches what the build would charge", q.Cost == charged, $"quote={q.Cost} build={charged}"));
                r.Add(("Sites: the quoted price is above the floor, so the check can actually fail",
                       q.Cost > 500, $"{q.Cost}"));
                int dearer = SiteStore.BuildCost("_selftest", q.MarketValuePerUnit, q.Amount + 1, q.CostMultiplier);
                r.Add(("Sites: one more unit costs more, so the quote is sensitive to amount",
                       dearer > q.Cost, $"{q.Cost} -> {dearer}"));
                r.Add(("Sites: a quote reports a cycle time and an amount cap",
                       q.CycleMinutes > 0 && q.MaxAmount >= 1, $"{q.CycleMinutes} min, max {q.MaxAmount}"));

                // The client's figure is ignored entirely, not merely clamped - the trusted value sets the price.
                Dto.SiteBuildQuote lowball = SiteStore.QuoteBuild("_selftest", "Steel", qAmount, 1f, SiteArchetypes.Quarry, -1);
                r.Add(("Sites: an under-reported client value does not cheapen the quote",
                       lowball.Ok && lowball.Cost == q.Cost, $"honest={q.Cost} lowball={lowball.Cost}"));

                Purchase(r, qValue, qAmount);
            }
            }
            finally { ItemLabels.ItemLabelCache.OwnerSetValue("Steel", priorPinned ? priorValue : 0); }
            r.Add(("Sites: the pricing checks leave the owner's Steel pin as they found it",
                   ItemLabels.ItemLabelCache.ValueInfo("Steel") == (priorPinned ? priorValue : ItemLabels.ItemLabelCache.ValueInfo("Steel").value, priorPinned),
                   $"pinned={ItemLabels.ItemLabelCache.ValueInfo("Steel").pinned} (was {priorPinned})"));

            Dto.SiteBuildQuote bad = SiteStore.QuoteBuild("_selftest", "Steel", 0, 2f, SiteArchetypes.Quarry, -1);
            r.Add(("Sites: a zero-amount quote is refused, not priced",
                   !bad.Ok && bad.Cost == 0 && !string.IsNullOrEmpty(bad.Reason), bad.Reason));

            Dto.SiteBuildQuote noItem = SiteStore.QuoteBuild("_selftest", "", 5, 2f, SiteArchetypes.Quarry, -1);
            r.Add(("Sites: a quote with no item is refused, not priced",
                   !noItem.Ok && noItem.Cost == 0, noItem.Reason));

            Dto.SiteBuildQuote echo = SiteStore.QuoteBuild("_selftest", "Steel", 7, 2f, "", -1);
            r.Add(("Sites: a quote echoes the request verbatim so a stale reply can be told apart",
                   echo.ItemDefName == "Steel" && echo.Amount == 7 && echo.Archetype == "",
                   $"{echo.ItemDefName}/{echo.Amount}/'{echo.Archetype}'"));

            return r;
        }

        // The purchase itself: a built site stores the server's plan (trusted value, clamped tax, the preset's work skill),
        // never the request, charges the quoted price, and a player at the cap is refused before anything is charged.
        // Farmland on Steel, with archetype gating off, so the preset skill (Plants) differs from the classified one (Mining).
        private static void Purchase(List<(string, bool, string)> r, float value, int amount)
        {
            string builder = "_selftest_b" + System.Guid.NewGuid().ToString("N").Substring(0, 8);
            int tile = 860000 + new System.Random().Next(0, 9000);
            SitesConfig cfg = SitesConfig.Current;
            bool wasArch = cfg.Archetypes.Enabled, wasCustom = cfg.AllowCustomSites;
            int wasCap = cfg.Limits.PerPlayer, wasCooldown = cfg.Limits.BuildCooldownMinutes;
            var phases = new List<string>();
            try
            {
                cfg.Archetypes.Enabled = false; cfg.AllowCustomSites = true; cfg.Limits.PerPlayer = 1; cfg.Limits.BuildCooldownMinutes = 0;
                if (!Treasury.TreasuryStore.DepositSilver(builder, 100_000, "selftest seed")) { r.Add(("Sites: a build stores the server's plan", false, "seed")); return; }
                Dto.SiteBuildQuote quote = SiteStore.QuoteBuild(builder, "Steel", amount, 1f, SiteArchetypes.Farmland, tile);
                long before = Treasury.TreasuryStore.GetPersonalSilver(builder);
                var built = SiteStore.Build(builder, tile, "Steel", amount, 1f, Dto.SiteEntry.AccessPublic, 90, Dto.SiteEntry.DestTreasury, 3, SiteArchetypes.Farmland);
                long paid = before - Treasury.TreasuryStore.GetPersonalSilver(builder);
                Dto.SiteEntry s = SiteStore.SiteForTest(tile);
                string preset = SiteArchetypes.DefaultSkillFor(SiteArchetypes.Farmland);
                bool stored = built.ok && s != null && s.MarketValuePerUnit == value && s.OwnerTaxPercent == 50 && s.RelevantSkillDef == preset
                           && preset != SiteOutputRules.SkillByName("Steel") && quote.Ok && paid == quote.Cost;
                r.Add(("Sites: a build stores the server's plan and charges the quoted price", stored,
                       $"built={built.ok} ({built.reason}) value={s?.MarketValuePerUnit} tax={s?.OwnerTaxPercent} skill={s?.RelevantSkillDef} paid={paid} quote={quote.Cost}"));

                SiteStore.AtPurchasePhaseForTest = ph => phases.Add(ph);
                var capped = SiteStore.Build(builder, tile + 1, "Steel", amount, 1f, Dto.SiteEntry.AccessPublic, 0, Dto.SiteEntry.DestTreasury, 3, SiteArchetypes.Farmland);
                r.Add(("Sites: a build past the player's cap is refused before anything is charged", !capped.ok && !phases.Contains("charged"),
                       $"built={capped.ok} ({capped.reason}) phases=[{string.Join(",", phases)}]"));
            }
            finally
            {
                SiteStore.AtPurchasePhaseForTest = null;
                cfg.Archetypes.Enabled = wasArch; cfg.AllowCustomSites = wasCustom; cfg.Limits.PerPlayer = wasCap; cfg.Limits.BuildCooldownMinutes = wasCooldown;
                SiteStore.RemoveSiteForTest(tile); SiteStore.RemoveSiteForTest(tile + 1); SiteStore.SaveToDisk();
                Treasury.TreasuryStore.PurgeOwnerForTest(builder);
            }
        }
    }
}
