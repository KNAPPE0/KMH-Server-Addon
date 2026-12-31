using System.Collections.Generic;

namespace KMHServerAddon.Items
{
    // Clone correctness is item-loss-critical: a dropped field or a shared Warnings list corrupts stored goods.
    internal static class KmhItemServiceSelfTest
    {
        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();

            var src = new KmhThingPayload
            {
                SchemaVersion = 2, DefName = "MeleeWeapon_LongSword", StuffDefName = "Steel", StackCount = 1,
                HitPoints = 90, MaxHitPoints = 100, Quality = 5, Tainted = false, ScribeXml = "<blob/>",
                Fidelity = "full", DisplayLabel = "Steel longsword", MarketValue = 220L, Fingerprint = "fp1",
                Legacy = false, Warnings = new List<string> { "w1" }, Mergeable = false, Splittable = true,
                RotProgressTicks = 0,
            };

            var clone = KmhItemService.ClonePayload(src, 7);
            bool fields = clone.SchemaVersion == src.SchemaVersion
                && clone.DefName == src.DefName && clone.StuffDefName == src.StuffDefName
                && clone.HitPoints == src.HitPoints && clone.MaxHitPoints == src.MaxHitPoints
                && clone.Quality == src.Quality && clone.Tainted == src.Tainted
                && clone.ScribeXml == src.ScribeXml && clone.Fidelity == src.Fidelity
                && clone.DisplayLabel == src.DisplayLabel && clone.MarketValue == src.MarketValue
                && clone.Fingerprint == src.Fingerprint && clone.Legacy == src.Legacy
                && clone.Mergeable == src.Mergeable && clone.Splittable == src.Splittable
                && clone.RotProgressTicks == src.RotProgressTicks;
            r.Add(("Item: clone preserves all state", fields && clone.StackCount == 7,
                fields ? "count set to 7, all 18 fields copied" : $"a field was dropped (splittable={clone.Splittable})"));

            // Every property set away from its default, so a dropped one (Tainted included) or one added later is caught.
            var full = new KmhThingPayload();
            var props = new List<System.Reflection.PropertyInfo>();
            int n = 0;
            foreach (System.Reflection.PropertyInfo p in typeof(KmhThingPayload).GetProperties())
            {
                if (!p.CanWrite || p.Name == nameof(KmhThingPayload.Warnings) || p.Name == nameof(KmhThingPayload.StackCount)
                    || p.Name == nameof(KmhThingPayload.Facts)) continue;
                object v = p.PropertyType == typeof(bool) ? (object)!(bool)p.GetValue(full) : p.PropertyType == typeof(int) ? 700 + ++n
                         : p.PropertyType == typeof(long) ? 9000L + ++n : p.PropertyType == typeof(string) ? "v" + ++n : null;
                if (v == null) { props.Add(null); continue; }
                p.SetValue(full, v);
                props.Add(p);
            }
            KmhThingPayload copied = KmhItemService.ClonePayload(full, 1);
            var dropped = new List<string>();
            foreach (System.Reflection.PropertyInfo p in props)
                if (p == null) dropped.Add("(a property of an untested type)");
                else if (!Equals(p.GetValue(full), p.GetValue(copied))) dropped.Add(p.Name);
            r.Add(("Item: clone copies every payload property, each set away from its default",
                   dropped.Count == 0 && props.Count >= 16, dropped.Count == 0 ? $"{props.Count} properties" : "dropped: " + string.Join(", ", dropped)));

            // Facts are derived per view; a clone may be stored, so it must never carry them.
            KmhThingPayload shown = KmhItemService.ClonePayload(src, 1);
            shown.Facts = new KmhItemFacts { Ingredients = new List<string> { "RawRice" }, RotMin = 1, RotMax = 2 };
            r.Add(("Item: a clone leaves the display-only facts behind",
                   KmhItemService.ClonePayload(shown, 1).Facts == null && KmhItemService.CloneWithoutBlob(shown).Facts == null,
                   "facts not copied into a clone or a blob-less copy"));

            clone.Warnings.Add("w2");
            r.Add(("Item: clone deep-copies Warnings",
                src.Warnings.Count == 1 && clone.Warnings.Count == 2, $"src={src.Warnings.Count} clone={clone.Warnings.Count}"));

            var noWarn = new KmhThingPayload { DefName = "Steel", Warnings = null };
            var nwClone = KmhItemService.ClonePayload(noWarn, 3);
            r.Add(("Item: null Warnings clones to empty", nwClone.Warnings != null && nwClone.Warnings.Count == 0, "no NRE"));

            var stripped = KmhItemService.CloneWithoutBlob(src);
            r.Add(("Item: CloneWithoutBlob drops blob only",
                stripped.ScribeXml == "" && stripped.DefName == src.DefName && stripped.StackCount == src.StackCount,
                "blob gone, rest intact"));

            bool plan =
                KmhItemService.PlanTake(10, 10, false) == KmhItemService.TakeKind.Whole &&
                KmhItemService.PlanTake(10, 20, false) == KmhItemService.TakeKind.Whole &&
                KmhItemService.PlanTake(10, 4, true)  == KmhItemService.TakeKind.Split &&
                KmhItemService.PlanTake(10, 4, false) == KmhItemService.TakeKind.Skip  &&
                KmhItemService.PlanTake(10, 0, true)  == KmhItemService.TakeKind.Skip;
            r.Add(("Item: PlanTake whole/split/skip", plan, "all four cases correct"));

            Split(r);
            Fingerprint(r);
            Chunks(r);
            Prices(r);
            Merge(r);
            Value(r);
            return r;
        }

        private static void Value(List<(string, bool, string)> r)
        {
            bool defs = true;
            foreach (string k in new[] { null, "", "Steel", "Bed|WoodLog|4", "MinifiedThing||0|Bed", "|x", "a|" })
                defs &= Util.ItemKey.DefOf(k) == (k ?? "").Split('|')[0];
            r.Add(("Value: a key's def is its first segment, whatever its shape", defs, "matches Split for 7 shapes"));

            const string Probe = "KmhSelftestValueProbe";
            Features.ItemLabels.ItemLabelCache.OwnerSetValue(Probe, 7);
            try
            {
                var lot = new List<KmhThingPayload> { Pay(Probe), new KmhThingPayload { DefName = Probe, StackCount = 3 }, null };
                long payloads = KmhItemSafety.ValueOfPayloads(lot);
                long items = KmhItemSafety.ValueOfItems(new Dictionary<string, int> { [Probe] = 2, [Util.ItemKey.Compose(Probe, "Steel", 4)] = 1, [""] = 5 });
                long fallback = KmhItemSafety.LotValue(null, Probe + "|Steel|4", 5);
                long held = KmhItemSafety.LotValue(lot, Probe, 5);
                bool ok = payloads == 28 && items == 21 && fallback == 35 && held == 28 && KmhItemSafety.ValueOfItems(null) == 0;
                r.Add(("Value: escrowed goods price by def, a full key as its def, payloads before the compact count", ok,
                       $"payloads={payloads} items={items} fallback={fallback} held={held}"));
            }
            finally { Features.ItemLabels.ItemLabelCache.OwnerSetValue(Probe, 0); }
        }

        private static KmhThingPayload Pay(string def, string stuff = "", int q = 0, int hp = -1, bool tainted = false, string blob = "", bool mergeable = false)
            => new KmhThingPayload { DefName = def, StuffDefName = stuff, Quality = q, HitPoints = hp, MaxHitPoints = 100, Tainted = tainted, ScribeXml = blob, Mergeable = mergeable, StackCount = 1 };

        private static void Split(List<(string, bool, string)> r)
        {
            // Scribed but vouched splittable: the modded-stack shape that divides without being mergeable.
            var vault = new List<KmhThingPayload>
            {
                new KmhThingPayload
                {
                    DefName = "WoodPlank", StackCount = 75, ScribeXml = "<blob/>", Fingerprint = "fp-split",
                    Splittable = true, Mergeable = false,
                },
            };

            List<KmhThingPayload> taken = KmhPayloadEscrow.PopUnits(vault, 20);
            r.Add(("Split: a stack taken off a splittable stack is itself still splittable",
                taken.Count == 1 && taken[0].Splittable && KmhPayloadEscrow.IsSplittable(taken[0]),
                taken.Count == 1 ? $"splittable={taken[0].Splittable}" : $"{taken.Count} stack(s) returned"));

            r.Add(("Split: dividing a stack neither creates nor loses units",
                KmhPayloadEscrow.TotalUnits(taken) == 20 && KmhPayloadEscrow.TotalUnits(vault) == 55
                && vault[0].Splittable && vault[0].ScribeXml == "<blob/>",
                $"took {KmhPayloadEscrow.TotalUnits(taken)}, left {KmhPayloadEscrow.TotalUnits(vault)}"));

            List<KmhThingPayload> again = KmhPayloadEscrow.PopUnits(taken, 5);
            r.Add(("Split: a stack that has already been split does not become all-or-nothing",
                KmhPayloadEscrow.TotalUnits(again) == 5 && KmhPayloadEscrow.TotalUnits(taken) == 15,
                $"{KmhPayloadEscrow.TotalUnits(again)} taken, {KmhPayloadEscrow.TotalUnits(taken)} left"));
        }

        private static void Fingerprint(List<(string, bool, string)> r)
        {
            var a = Pay("Steel", "", 0, -1);
            r.Add(("Fingerprint: stable for identical input",
                KmhItemSafety.GetStateFingerprint(a) == KmhItemSafety.GetStateFingerprint(Pay("Steel", "", 0, -1)), "same in, same out"));

            string baseFp = KmhItemSafety.GetStateFingerprint(Pay("Plasteel", "", 3, 80, false));
            bool distinct =
                baseFp != KmhItemSafety.GetStateFingerprint(Pay("Steel",    "", 3, 80, false))
                && baseFp != KmhItemSafety.GetStateFingerprint(Pay("Plasteel", "", 5, 80, false))
                && baseFp != KmhItemSafety.GetStateFingerprint(Pay("Plasteel", "", 3, 60, false))
                && baseFp != KmhItemSafety.GetStateFingerprint(Pay("Plasteel", "", 3, 80, true));
            r.Add(("Fingerprint: distinct on any identity change", distinct, "def/quality/hp/taint each differ"));

            // Withdrawals find a vault row by this, so it must equal the client's KmhThingCapture.Fingerprint, which pins
            // the same two vectors. Computed outside both codebases from the recipe (SHA-256 of the '|'-joined fields).
            var gun = new KmhThingPayload { DefName = "Gun_Revolver", StuffDefName = "", Quality = 5, HitPoints = 80, MaxHitPoints = 100,
                                            ScribeXml = "<kmhthing><t><def>Gun_Revolver</def></t></kmhthing>" };
            var steel = new KmhThingPayload { DefName = "Steel", StuffDefName = "", Quality = 0, HitPoints = -1, MaxHitPoints = -1, Tainted = true };
            string fa = KmhItemSafety.GetStateFingerprint(gun), fb = KmhItemSafety.GetStateFingerprint(steel);
            r.Add(("Fingerprint: equals the reference vectors the client pins too", fa == "34201fe89fcd0015" && fb == "857199b7c1d0fea2",
                $"gun {fa}, steel {fb}"));
        }

        // As the game saves them: a chunk lying in a stockpile, and the same thing with something of its own to remember.
        private static KmhThingPayload Chunk(int n, int hp = 300, string extra = "")
        {
            var p = Pay("ChunkMarble", hp: hp, blob: $"<kmhthing><t><def>ChunkMarble</def><id>ChunkMarble{n}</id><map>0</map><pos>({n}, 0, 9)</pos>"
                + $"<rot>{n % 4}</rot><health>{hp}</health><stackCount>1</stackCount><questTags IsNull=\"True\" /><spawnedTick>{n * 7}</spawnedTick>{extra}</t></kmhthing>");
            p.MaxHitPoints = 300; p.Fidelity = KmhThingPayload.FidelityFull;
            p.Fingerprint = KmhItemSafety.GetStateFingerprint(p);
            return p;
        }

        private static void Chunks(List<(string, bool, string)> r)
        {
            string who = "selftest_chunk_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            try
            {
                for (int i = 1; i <= 200; i++) Features.Treasury.TreasuryStore.DepositPayload(who, Chunk(i, i % 50 == 0 ? 280 : 300));
                var shown = Features.Treasury.TreasuryStore.GetSnapshotFor(who).ItemPayloads;
                int stored = Features.Treasury.TreasuryStore.StoredPayloadsForTest(who).Count;
                r.Add(("Chunks: two hundred become one stack and one row", stored == 1 && shown.Count == 1 && shown[0].StackCount == 200,
                       $"stored {stored}, shown {shown.Count}"));

                var some = Features.Treasury.TreasuryStore.WithdrawPayloads(who, shown[0].Fingerprint, 60);
                long gone = Features.Treasury.TreasuryStore.Discard(who, shown[0].Fingerprint, "ChunkMarble", 100);
                long left = Features.Treasury.TreasuryStore.StoredPayloadsForTest(who).Sum(p => (long)p.StackCount);
                r.Add(("Chunks: any number can be withdrawn or discarded at once", some?.Sum(p => p.StackCount) == 60 && gone == 100 && left == 40,
                       $"withdrew {some?.Sum(p => p.StackCount)}, discarded {gone}, left {left}"));
            }
            finally { Features.Treasury.TreasuryStore.PurgeOwnerForTest(who); }

            KmhThingPayload named = Chunk(3, extra: "<skill>Cooking</skill>"), tagged = Chunk(4);
            tagged.ScribeXml = tagged.ScribeXml.Replace("<questTags IsNull=\"True\" />", "<questTags><li>q</li></questTags>");
            KmhThingPayload good = Chunk(5), pair = Chunk(6); good.Quality = 4; pair.StackCount = 2;
            r.Add(("Chunks: an item with state of its own, a quality or a quest tag is never merged this way",
                   KmhItemSafety.IsPlainSingle(Chunk(1)) && !KmhItemSafety.IsPlainSingle(named) && !KmhItemSafety.IsPlainSingle(tagged)
                   && !KmhItemSafety.IsPlainSingle(good) && !KmhItemSafety.IsPlainSingle(pair)
                   && KmhItemSafety.DisplayKey(Chunk(1)) != KmhItemSafety.DisplayKey(named), ""));
        }

        private static void Prices(List<(string, bool, string)> r)
        {
            const string meat = "SelftestInsectMeat", rock = "SelftestChunk", gun = "SelftestRifle", odd = "SelftestUnheardOf";
            try
            {
                long before = Features.Moderation.KmhEconomyGuard.ValueOfItem(meat, 5000);
                Features.ItemLabels.ItemLabelCache.ApplyValues(new Dictionary<string, long> { { gun, 400 } });
                Features.ItemLabels.ItemLabelCache.ApplyPrices(new Dictionary<string, long> { { meat, 500 }, { rock, 0 }, { gun, 0 } });
                long after = Features.Moderation.KmhEconomyGuard.ValueOfItem(meat, 5000), rocks = Features.Moderation.KmhEconomyGuard.ValueOfItem(rock, 200);
                long rifle = Features.Moderation.KmhEconomyGuard.ValueOfItem(gun, 2), unknown = Features.Moderation.KmhEconomyGuard.ValueOfItem(odd, 3);
                r.Add(("Prices: 5,000 meat at half a silver count as 2,500, not as 50,000", before == 50_000 && after == 2_500, $"{before} -> {after}"));
                r.Add(("Prices: worthless items cost almost nothing, unknown ones still count, and a price cannot undercut a known value",
                       rocks == 20 && unknown == 30 && rifle == 800, $"chunks {rocks}, unknown {unknown}, rifle {rifle}"));
            }
            finally { foreach (string d in new[] { meat, rock, gun, odd }) Features.ItemLabels.ItemLabelCache.ForgetValueForTest(d); }
        }

        private static void Merge(List<(string, bool, string)> r)
        {
            // The two rules the treasury stacks by (AddPayloadLocked): fungible first, then exact.
            static bool Merges(KmhThingPayload a, KmhThingPayload b) => KmhItemSafety.CanMergeFungible(a, b) || KmhItemSafety.CanSafelyMerge(a, b);

            bool notSame =
                !Merges(Pay("Longsword", "Steel"),    Pay("Longsword", "Plasteel")) &&
                !Merges(Pay("Longsword", "Steel", 3), Pay("Longsword", "Steel", 5)) &&
                !Merges(Pay("Shirt", "", 0, 100, false), Pay("Shirt", "", 0, 100, true));
            r.Add(("Merge: same def but different identity does not merge", notSame, "material/quality/taint block"));

            bool unique = !Merges(Pay("Longsword", "Steel", 4, 90, false, blob: "<x/>"), Pay("Longsword", "Steel", 4, 90, false, blob: "<x/>"));
            r.Add(("Merge: saved-state instance stays unique", unique, "a scribe blob never stacks"));

            bool exact = KmhItemSafety.CanSafelyMerge(Pay("Steel", "", 0, -1), Pay("Steel", "", 0, -1))
                      && !KmhItemSafety.CanSafelyMerge(Pay("Steel", "", 0, 90), Pay("Steel", "", 0, 80));
            r.Add(("Merge: identical plain items exact-stack, and plain items in different condition do not", exact, "exact stack"));

            KmhThingPayload fresh = Pay("Meal", "", 0, 90, false, mergeable: true), worn = Pay("Meal", "", 0, 40, false, mergeable: true);
            bool fung = KmhItemSafety.CanMergeFungible(fresh, worn) && !KmhItemSafety.CanSafelyMerge(fresh, worn)
                     && !KmhItemSafety.CanMergeFungible(Pay("Meal", "", 0, 90), Pay("Meal", "", 0, 40));
            r.Add(("Merge: fungible merges across wear, and only payloads marked mergeable do", fung, "fungible"));

            var t = Pay("Meal", "", 0, 100, false, mergeable: true); t.StackCount = 3; t.RotProgressTicks = 0;
            var inc = Pay("Meal", "", 0, 40, false, mergeable: true); inc.StackCount = 1; inc.RotProgressTicks = 400;
            KmhItemSafety.MergeFungible(t, inc);
            bool avg = t.StackCount == 4 && t.HitPoints == 85 && t.RotProgressTicks == 100;   // (100*3+40*1)/4=85, (0*3+400*1)/4=100
            r.Add(("Merge: fungible weight-averages wear", avg, $"count {t.StackCount}, hp {t.HitPoints}, rot {t.RotProgressTicks}"));

            // Saved as the game scribes a stack: what places, counts or ages it differs per stack; ingredients are what it is.
            static string Meal(string id, string pos, int count, int rot, string ingredients)
                => $"<savegame><t Class=\"ThingWithComps\"><def>MealSimple</def><id>{id}</id><map>0</map><pos>{pos}</pos>"
                 + $"<stackCount>{count}</stackCount><health>50</health><rotProg>{rot}</rotProg><forbidden>False</forbidden>"
                 + $"<ingredients>{ingredients}</ingredients></t></savegame>";
            KmhThingPayload Food(string blob) { var p = Pay("MealSimple", "", 0, 50, false, mergeable: true); p.ScribeXml = blob; return p; }
            string clean = "<li>RawPotatoes</li>", human = "<li>Meat_Human</li><li>RawPotatoes</li>";
            bool sameKindMerges = KmhItemSafety.CanMergeFungible(Food(Meal("MealSimple1", "(1, 0, 2)", 4, 900, clean)),
                                                                 Food(Meal("MealSimple2", "(7, 0, 3)", 9, 30000, clean)));
            bool ingredientsKept = !KmhItemSafety.CanMergeFungible(Food(Meal("MealSimple1", "(1, 0, 2)", 4, 900, clean)),
                                                                   Food(Meal("MealSimple2", "(1, 0, 2)", 4, 900, human)));
            bool blobVsNone = !KmhItemSafety.CanMergeFungible(Food(Meal("MealSimple1", "(1, 0, 2)", 4, 900, clean)), Food(""));
            string owner = "selftest_food_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            int rows;
            bool stored;
            try
            {
                stored = Features.Treasury.TreasuryStore.DepositPayload(owner, Food(Meal("MealSimple1", "(1, 0, 2)", 4, 900, clean)))
                      && Features.Treasury.TreasuryStore.DepositPayload(owner, Food(Meal("MealSimple2", "(1, 0, 2)", 4, 900, human)))
                      && Features.Treasury.TreasuryStore.DepositPayload(owner, Food(Meal("MealSimple3", "(5, 0, 5)", 2, 100, clean)));
                Features.Treasury.TreasuryStore.CompactFungiblePayloads();
                rows = Features.Treasury.TreasuryStore.StoredPayloadsForTest(owner).Count;
            }
            finally { Features.Treasury.TreasuryStore.PurgeOwnerForTest(owner); }
            r.Add(("Merge: food stacks merge across count, wear and place, but never across ingredients, in the vault too",
                   sameKindMerges && ingredientsKept && blobVsNone && stored && rows == 2,
                   $"sameMeal={sameKindMerges} ingredientsKept={ingredientsKept} savedVsUnsaved={blobVsNone} stored={stored} vaultRows={rows} (expected 2)"));

            // Ten x75 stacks of human meat as the game saves them: each with its own spawn ticks, tick delta and reveal flag.
            KmhThingPayload Meat(int i)
            {
                int spawned = 120000 + 3600 * i;
                var p = Pay("Meat_Human", "", 0, 60, false, mergeable: true);
                p.StackCount = 75; p.Splittable = true; p.RotProgressTicks = 1000 * i; p.Fingerprint = "selftest-meat-" + i;
                p.ScribeXml = $"<savegame><t Class=\"ThingWithComps\"><def>Meat_Human</def><tickDelta>{i % 5}</tickDelta><id>Meat_Human{500 + i}</id>"
                            + $"<map>0</map><pos>(3, 0, {i})</pos><rot>{i % 4}</rot><health>60</health><stackCount>75</stackCount><spawnedTick>{spawned}</spawnedTick>"
                            + $"<despawnedTick>{spawned + 77}</despawnedTick><beenRevealed>{(i % 2 == 0 ? "True" : "False")}</beenRevealed>"
                            + $"<forbidden>False</forbidden><rotProg>{1000 * i}</rotProg></t></savegame>";
                return p;
            }
            string meatOwner = "selftest_meat_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            int deposited = 0, meatRows = -1, before = -1, took = -1, after = -1;
            try
            {
                for (int i = 0; i < 10; i++) if (Features.Treasury.TreasuryStore.DepositPayload(meatOwner, Meat(i))) deposited += 75;
                List<KmhThingPayload> held = Features.Treasury.TreasuryStore.StoredPayloadsForTest(meatOwner);
                meatRows = held.Count;
                before = held.Sum(p => p.StackCount);
                List<KmhThingPayload> got = held.Count == 0 ? null
                    : Features.Treasury.TreasuryStore.WithdrawPayloads(meatOwner, held[0].Fingerprint, 300, "selftest");
                took = got?.Sum(p => p.StackCount) ?? 0;
                after = Features.Treasury.TreasuryStore.StoredPayloadsForTest(meatOwner).Sum(p => p.StackCount);
            }
            finally { Features.Treasury.TreasuryStore.PurgeOwnerForTest(meatOwner); }
            r.Add(("Merge: ten deposited x75 stacks of meat are one vault row of 750; taking 300 leaves exactly 450",
                   deposited == 750 && meatRows == 1 && before == 750 && took == 300 && after == 450,
                   $"deposited {deposited}, rows {meatRows}, held {before}, took {took}, left {after}"));
        }
    }
}
