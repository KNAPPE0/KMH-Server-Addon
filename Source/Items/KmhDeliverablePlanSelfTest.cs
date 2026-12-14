using System.Collections.Generic;
using System.Linq;

namespace KMHServerAddon.Items
{
    // What a fill charges for and what it hands over agree only while both divide stacks the same way.
    internal static class KmhDeliverablePlanSelfTest
    {
        private static KmhThingPayload P(int stack, bool scribed, bool mergeable)
            => new KmhThingPayload
            {
                DefName = "Thing", StackCount = stack,
                ScribeXml = scribed ? "<xml/>" : "", Mergeable = mergeable,
            };

        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();

            r.Add(("Payload: a plain stack splits", KmhPayloadEscrow.IsSplittable(P(5, false, false)), ""));
            r.Add(("Payload: a scribed unique stack does NOT split", !KmhPayloadEscrow.IsSplittable(P(5, true, false)), ""));
            r.Add(("Payload: a scribed but fungible stack splits", KmhPayloadEscrow.IsSplittable(P(5, true, true)), ""));
            r.Add(("Payload: null never splits", !KmhPayloadEscrow.IsSplittable(null), ""));

            var splitNotMerge = new KmhThingPayload { StackCount = 75, ScribeXml = "<blob/>", Splittable = true, Mergeable = false };
            r.Add(("Payload: a stack can be splittable without being mergeable",
                   KmhPayloadEscrow.IsSplittable(splitNotMerge) && !splitNotMerge.Mergeable,
                   "one physical x75 stack must not force a 75-unit withdrawal"));

            var oneStack = new List<KmhThingPayload> { splitNotMerge };
            bool partials = KmhPayloadEscrow.DeliverableUnits(oneStack, 1) == 1
                         && KmhPayloadEscrow.DeliverableUnits(oneStack, 74) == 74
                         && KmhPayloadEscrow.DeliverableUnits(oneStack, 75) == 75
                         && KmhPayloadEscrow.DeliverableUnits(oneStack, 76) == 75;
            r.Add(("Payload: a splittable x75 stack delivers 1, 74, 75 and caps at 75", partials, ""));

            var ten = new List<KmhThingPayload>();
            for (int i = 0; i < 10; i++)
                ten.Add(new KmhThingPayload { StackCount = 75, ScribeXml = "<blob/>", Splittable = true, Mergeable = false });
            r.Add(("Payload: ten splittable x75 stacks deliver exact totals and never more than they hold",
                   KmhPayloadEscrow.DeliverableUnits(ten, 149) == 149
                   && KmhPayloadEscrow.DeliverableUnits(ten, 150) == 150
                   && KmhPayloadEscrow.DeliverableUnits(ten, 750) == 750
                   && KmhPayloadEscrow.DeliverableUnits(ten, 800) == 750, ""));

            // Never loosen this: splitting an unvouched blob would duplicate the saved state.
            r.Add(("Payload: an unvouched unique blob is still atomic",
                   !KmhPayloadEscrow.IsSplittable(new KmhThingPayload { StackCount = 5, ScribeXml = "<blob/>" }), ""));

            KmhThingPayload Bone(string blob) => new KmhThingPayload
            { DefName = "Bone", StackCount = 75, ScribeXml = blob, Splittable = true, Fingerprint = "fp" + blob };

            // A row's take drains its whole group, so a group holding two saved states would sell one item as the other.
            var vault = new List<KmhThingPayload> { Bone("<a/>"), Bone("<b/>"), Bone("<c/>"), Bone("<d/>"), Bone("<a/>") };
            List<KmhThingPayload> shown = Features.Treasury.TreasuryStore.GroupForDisplay(vault);
            r.Add(("Treasury: stacks with different saved state are separate rows; identical ones still share a row",
                   shown.Count == 4 && shown[0].StackCount == 150,
                   $"{vault.Count} stored rows -> {shown.Count} shown, {(shown.Count > 0 ? shown[0].StackCount : 0)} units in the first"));

            r.Add(("Treasury: grouping for display never alters the stored rows",
                   vault.Count == 5 && vault[0].StackCount == 75 && vault[0].ScribeXml == "<a/>",
                   "the blobs are what a modded item's identity lives in"));

            var planks = new List<KmhThingPayload>
            {
                new KmhThingPayload { DefName = "WoodPlank", StackCount = 75, HitPoints = 150, MaxHitPoints = 150, Fingerprint = "a" },
                new KmhThingPayload { DefName = "WoodPlank", StackCount = 75, HitPoints = 149, MaxHitPoints = 150, Fingerprint = "b" },
                new KmhThingPayload { DefName = "WoodPlank", StackCount = 75, HitPoints = 150, MaxHitPoints = 150, Tainted = true, Fingerprint = "c" },
                new KmhThingPayload { DefName = "WoodPlank", StackCount = 75, HitPoints = 150, MaxHitPoints = 150, ScribeXml = "<x/>", Fingerprint = "d" },
            };
            r.Add(("Treasury: damage, taint and kept-state keep otherwise identical items in separate rows",
                   Features.Treasury.TreasuryStore.GroupForDisplay(planks).Count == 4,
                   "a damaged plank must never be shown as the same row as an undamaged one"));

            KmhThingPayload Meat(string def, int rot, int hp, string fp) => new KmhThingPayload
            {
                DefName = def, StackCount = 75, HitPoints = hp, MaxHitPoints = 60, Mergeable = true, Splittable = true, Fingerprint = fp, RotProgressTicks = rot,
                // As RimWorld 1.6 and 1.7 save a stack: every one carries its own id, tick delta, spawn ticks and reveal flag.
                ScribeXml = $"<thing Class=\"ThingWithComps\"><def>{def}</def><tickDelta>{rot % 7}</tickDelta><id>{def}{fp}</id><map>0</map>"
                          + $"<pos>({rot % 50}, 0, 3)</pos><health>{hp}</health><stackCount>75</stackCount><spawnedTick>{90000 + rot}</spawnedTick>"
                          + $"<despawnedTick>{95000 + rot}</despawnedTick><beenRevealed>{(rot % 2 == 0 ? "True" : "False")}</beenRevealed>"
                          + $"<rotProg>{rot}</rotProg></thing>",
            };
            var meat = new List<KmhThingPayload>();
            for (int i = 0; i < 10; i++) meat.Add(Meat("Meat_Human", 1000 * i + i, 60 - i, "h" + i));
            meat.Add(Meat("Meat_Cow", 500, 60, "c0"));
            List<KmhThingPayload> meatRows = Features.Treasury.TreasuryStore.GroupForDisplay(meat);
            r.Add(("Treasury: ten x75 stacks of meat saved at different times show as one row of 750; another meat stays apart",
                   meatRows.Count == 2 && meatRows[0].DefName == "Meat_Human" && meatRows[0].StackCount == 750 && meatRows[1].StackCount == 75,
                   string.Join(", ", meatRows.ConvertAll(x => $"{x.DefName} x{x.StackCount}"))));

            KmhThingPayload quest = Meat("Meat_Human", 5, 60, "q");
            quest.ScribeXml = quest.ScribeXml.Replace("<rotProg>", "<questTags><li>selftest</li></questTags><rotProg>");
            r.Add(("Items: meat stacks that differ only in when they spawned merge on deposit; a quest's meat does not",
                   KmhItemSafety.CanMergeFungible(meat[0], meat[7]) && KmhItemSafety.CanMergeFungible(meat[3], meat[4])
                   && !KmhItemSafety.CanMergeFungible(meat[0], quest) && !KmhItemSafety.CanMergeFungible(meat[0], meat[10]),
                   "spawnedTick, despawnedTick, tickDelta and beenRevealed are per stack; questTags are what the item is"));

            // As the game scribes a meal (KmhThingScribe: <kmhthing><t>); the crate holds a meal of its own.
            string MealXml(string ingredients, long rot) =>
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<kmhthing>\n\t<t Class=\"ThingWithComps\">\n\t\t<def>MealSimple</def>\n\t\t<id>MealSimple4410</id>\n"
              + $"\t\t<stackCount>10</stackCount>\n\t\t<rotProg>{rot}</rotProg>\n\t\t<ingredients>\n{ingredients}\t\t</ingredients>\n\t</t>\n</kmhthing>";
            string Li(params string[] defs) => string.Concat(defs.Select(d => $"\t\t\t<li>{d}</li>\n"));
            string crate = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<kmhthing>\n\t<t Class=\"Building_Crate\">\n\t\t<def>Crate</def>\n\t\t<innerContainer>\n"
                         + "\t\t\t<innerList>\n\t\t\t\t<li>\n\t\t\t\t\t<def>MealSimple</def>\n\t\t\t\t\t<rotProg>777</rotProg>\n\t\t\t\t\t<ingredients>\n\t\t\t\t\t\t<li>Meat_Human</li>\n\t\t\t\t\t</ingredients>\n"
                         + "\t\t\t\t</li>\n\t\t\t</innerList>\n\t\t</innerContainer>\n\t</t>\n</kmhthing>";
            string[] rice = KmhItemFacts.IngredientsOf(MealXml(Li("RawRice", "Meat_Cow", "RawRice", "Rice&lt;color=red&gt;"), 0));
            r.Add(("Facts: a meal's ingredients come from its own saved state, not from what an item holds; odd names are dropped",
                   rice.SequenceEqual(new[] { "RawRice", "Meat_Cow" }) && KmhItemFacts.IngredientsOf(crate).Length == 0
                   && KmhItemFacts.IngredientsOf("<kmhthing><t><def>Steel</def></t></kmhthing>").Length == 0,
                   $"meal [{string.Join(",", rice)}], crate [{string.Join(",", KmhItemFacts.IngredientsOf(crate))}]"));

            KmhItemFacts mixedRot = meatRows.Count > 0 ? meatRows[0].Facts : null;
            r.Add(("Facts: a row of mixed freshness shows its least and most rotten stack, not its first stack's",
                   mixedRot != null && mixedRot.RotMin == 0 && mixedRot.RotMax == 9009 && mixedRot.Ingredients == null && meatRows[1].Facts?.RotMin == 500,
                   mixedRot == null ? "no facts" : $"rot {mixedRot.RotMin}..{mixedRot.RotMax}"));

            KmhThingPayload Meal(string ingredients, long rot, string fp) => new KmhThingPayload
            {
                DefName = "MealSimple", StackCount = 10, Mergeable = true, Splittable = true, RotProgressTicks = rot, Fingerprint = fp,
                ScribeXml = MealXml(ingredients, rot),
            };
            var meals = new List<KmhThingPayload> { Meal(Li("RawRice"), 6000, "r1"), Meal(Li("Meat_Human"), 100, "h1"), Meal(Li("RawRice"), 9000, "r2") };
            List<KmhThingPayload> mealRows = Features.Treasury.TreasuryStore.GroupForDisplay(meals);
            KmhThingPayload riceRow = mealRows.FirstOrDefault(x => x.Facts?.Ingredients?.Contains("RawRice") == true);
            r.Add(("Facts: meals of different ingredients are separate rows, each naming what it is made of",
                   mealRows.Count == 2 && riceRow != null && riceRow.StackCount == 20 && riceRow.Facts.RotMin == 6000 && riceRow.Facts.RotMax == 9000
                   && mealRows.Any(x => x.Facts?.Ingredients?.SequenceEqual(new[] { "Meat_Human" }) == true),
                   string.Join("; ", mealRows.Select(x => $"x{x.StackCount} [{string.Join(",", x.Facts?.Ingredients ?? new List<string>())}]"))));

            string[] Many(int from, int n) => Enumerable.Range(from, n).Select(i => "Modded_" + i).ToArray();
            var wide = new List<KmhThingPayload> { Meal(Li(Many(0, 10)), 0, "w1"), Meal(Li(Many(10, 10)), 0, "w2"), Meal(Li(Many(20, 10)), 0, "w3") };
            r.Add(("Facts: a row names at most 24 ingredients, however many its stacks or a modded meal hold",
                   KmhItemFacts.IngredientsOf(MealXml(Li(Many(0, 30)), 0)).Length == KmhItemFacts.MaxIngredients
                   && KmhItemFacts.Of(wide)?.Ingredients?.Count == KmhItemFacts.MaxIngredients,
                   $"one meal {KmhItemFacts.IngredientsOf(MealXml(Li(Many(0, 30)), 0)).Length}, three stacks {KmhItemFacts.Of(wide)?.Ingredients?.Count}"));

            var listing = new Features.Marketplace.Dto.MarketplaceListing { ItemDefName = "MealSimple", EscrowPayloads = new List<KmhThingPayload> { meals[0], meals[2] } };
            var shownListing = Features.Marketplace.MarketplaceStore.CopyForTest(listing);
            var auction = new Features.Auctions.Dto.AuctionDto { ItemDefName = "MealSimple", EscrowPayloads = new List<KmhThingPayload> { meals[1] } };
            var shownAuction = Features.Auctions.AuctionStore.CopyForTest(auction);
            var mail = new Features.Mail.Dto.MailMessage { AttachedPayloads = new List<KmhThingPayload> { meals[1] } };
            var shownMail = Features.Mail.MailStore.ForView(mail);
            r.Add(("Facts: listings, auctions and mail carry the escrowed goods' ingredients and freshness, without the blobs",
                   shownListing.EscrowPayloads == null && shownListing.ItemFacts?.Ingredients?.SequenceEqual(new[] { "RawRice" }) == true
                   && shownListing.ItemFacts.RotMin == 6000 && shownListing.ItemFacts.RotMax == 9000
                   && shownAuction.ItemFacts?.Ingredients?.SequenceEqual(new[] { "Meat_Human" }) == true
                   && shownMail.AttachedPayloads?[0].Facts?.Ingredients?.SequenceEqual(new[] { "Meat_Human" }) == true
                   && string.IsNullOrEmpty(shownMail.AttachedPayloads[0].ScribeXml), ""));

            string storedJson = Newtonsoft.Json.JsonConvert.SerializeObject(new { vault = meals, listing, auction });
            r.Add(("Facts: never stored - the stored stacks, listing and auction serialise without them",
                   !storedJson.Contains("\"facts\"") && !storedJson.Contains("\"item_facts\"") && listing.ItemFacts == null && meals.All(m => m.Facts == null)
                   && listing.EscrowPayloads.Count == 2, ""));

            var forged = Meal(Li("RawRice"), 10, "f1");
            forged.Facts = new KmhItemFacts { Ingredients = new List<string> { "Ambrosia" }, RotMin = 0, RotMax = 0 };
            bool validated = KmhItemSafety.ValidatePayload(forged);
            r.Add(("Facts: facts a client sends with a deposit are dropped; the server derives them from the blob",
                   validated && forged.Facts == null, $"valid={validated} facts={(forged.Facts == null ? "dropped" : "kept")}"));

            // A stack stored by v1.4.0: no rot, mergeable, splittable or facts fields.
            var v140 = Newtonsoft.Json.JsonConvert.DeserializeObject<KmhThingPayload>(
                "{\"schema_version\":1,\"def_name\":\"MealFine\",\"stuff_def_name\":\"\",\"stack_count\":4,\"hit_points\":-1,\"max_hit_points\":-1,\"quality\":0,"
              + "\"tainted\":false,\"scribe_xml\":\"<kmhthing><t><def>MealFine</def><ingredients><li>RawCorn</li><li>Meat_Pig</li></ingredients></t></kmhthing>\","
              + "\"fidelity\":\"full\",\"display_label\":\"fine meal\",\"market_value\":80,\"fingerprint\":\"v140a\",\"legacy\":false,\"warnings\":[]}");
            KmhItemFacts v140Facts = Features.Treasury.TreasuryStore.GroupForDisplay(new List<KmhThingPayload> { v140 })[0].Facts;
            KmhThingPayload Old(string xml, long rot = -1) => new KmhThingPayload { DefName = "Meat_Cow", StackCount = 30, RotProgressTicks = rot, ScribeXml = xml };
            const string agedMeat = "<kmhthing><t><def>Meat_Cow</def><rotProg>4500.4</rotProg></t></kmhthing>";
            KmhItemFacts aged = KmhItemFacts.Of(new[] { Old(agedMeat) });
            KmhItemFacts stored = KmhItemFacts.Of(new[] { Old(agedMeat, 100) });
            KmhItemFacts gear = KmhItemFacts.Of(new[] { Old("<kmhthing><t><def>Gun_Revolver</def><health>80</health></t></kmhthing>") });
            r.Add(("Facts: a v1.4.0 stack shows its ingredients and the freshness its saved state is delivered with; gear tells nothing",
                   v140Facts?.Ingredients?.SequenceEqual(new[] { "RawCorn", "Meat_Pig" }) == true && v140Facts.RotMin == 0 && v140Facts.RotMax == 0
                   && aged?.RotMin == 4500 && aged.RotMax == 4500 && aged.Ingredients == null && stored?.RotMin == 100 && stored.RotMax == 100
                   && gear == null && KmhItemFacts.RotOf(crate) == -1
                   && KmhItemFacts.Of(new[] { new KmhThingPayload { DefName = "Steel", StackCount = 5 } }) == null,
                   $"v140 {v140Facts?.RotMin}..{v140Facts?.RotMax} aged {aged?.RotMin} stored {stored?.RotMin} gear {(gear == null ? "none" : "facts")}"));

            r.Add(("Treasury: the same item in different stuff or quality stays separate",
                   Features.Treasury.TreasuryStore.GroupForDisplay(new List<KmhThingPayload>
                   {
                       new KmhThingPayload { DefName = "Bed", StuffDefName = "WoodLog", Fingerprint = "a" },
                       new KmhThingPayload { DefName = "Bed", StuffDefName = "Steel",   Fingerprint = "b" },
                       new KmhThingPayload { DefName = "Bed", StuffDefName = "Steel", Quality = 4, Fingerprint = "c" },
                   }).Count == 3, ""));

            var atomic5 = new List<KmhThingPayload> { P(5, true, false) };
            r.Add(("Deliverable: an atomic stack bigger than the need delivers nothing",
                   KmhPayloadEscrow.DeliverableUnits(atomic5, 3) == 0,
                   $"{KmhPayloadEscrow.DeliverableUnits(atomic5, 3)} unit(s)"));
            r.Add(("Deliverable: the same stack delivers whole when fully owed",
                   KmhPayloadEscrow.DeliverableUnits(atomic5, 5) == 5
                   && KmhPayloadEscrow.DeliverableUnits(atomic5, 9) == 5, ""));

            var split5 = new List<KmhThingPayload> { P(5, false, false) };
            r.Add(("Deliverable: a splittable stack fills partially",
                   KmhPayloadEscrow.DeliverableUnits(split5, 3) == 3, ""));

            // Owed 2: the atomic 4 contributes nothing and the plain 2 covers it, so the answer is 2, not 6 and not 0.
            var mixed = new List<KmhThingPayload> { P(4, true, false), P(2, false, false) };
            r.Add(("Deliverable: a later stack still fills what an atomic one cannot",
                   KmhPayloadEscrow.DeliverableUnits(mixed, 2) == 2,
                   $"{KmhPayloadEscrow.DeliverableUnits(mixed, 2)} unit(s)"));
            r.Add(("Deliverable: never reports more than it was asked for",
                   KmhPayloadEscrow.DeliverableUnits(mixed, 1) <= 1
                   && KmhPayloadEscrow.DeliverableUnits(mixed, 5) <= 5, ""));

            // The plan against the real split the fill runs (WantStore.SplitLegs), never a copy of the planner's own loop.
            var shapes = new List<List<KmhThingPayload>>
            {
                new List<KmhThingPayload> { P(1, false, false) },
                new List<KmhThingPayload> { P(5, true, false) },
                new List<KmhThingPayload> { P(3, true, true), P(4, true, false) },
                new List<KmhThingPayload> { P(2, false, false), P(6, true, false), P(1, true, false) },
                new List<KmhThingPayload> { P(4, true, false), P(4, true, false) },
            };
            bool matches = true; string firstBad = "";
            foreach (List<KmhThingPayload> shape in shapes)
                for (int want = 0; want <= 12; want++)
                {
                    int planned = KmhPayloadEscrow.DeliverableUnits(shape, want);
                    var tx = new Transactions.KmhTransaction { EscrowPayloads = new List<KmhThingPayload>(shape.ConvertAll(p => KmhItemService.ClonePayload(p, p.StackCount))) };
                    Features.WantBoard.WantStore.SplitLegs(tx, planned, isPayload: true);
                    int handed = 0, kept = 0, total = 0;
                    foreach (KmhThingPayload p in tx.CounterPayloads) handed += p.StackCount;
                    foreach (KmhThingPayload p in tx.EscrowPayloads) kept += p.StackCount;
                    foreach (KmhThingPayload p in shape) total += p.StackCount;
                    // Atomic stacks come out whole on one side or the other: cutting one duplicates its saved state.
                    string Atomic(IEnumerable<KmhThingPayload> ps) => string.Join(",", ps.Where(p => !KmhPayloadEscrow.IsSplittable(p)).Select(p => p.StackCount).OrderBy(n => n));
                    bool whole = Atomic(tx.CounterPayloads.Concat(tx.EscrowPayloads)) == Atomic(shape);
                    if ((planned != handed || handed + kept != total || !whole) && firstBad.Length == 0)
                    { matches = false; firstBad = $"want={want} planned={planned} handed={handed} kept={kept} of {total} atomicWhole={whole}"; }
                }
            r.Add(("Deliverable: the plan equals what the delivery loop hands over", matches,
                   firstBad.Length == 0 ? $"{shapes.Count} shapes x 13 quantities agree" : firstBad));

            bool conserves = true;
            foreach (List<KmhThingPayload> shape in shapes)
            {
                int total = 0; foreach (KmhThingPayload p in shape) total += p.StackCount;
                for (int want = 0; want <= 12; want++)
                    if (KmhPayloadEscrow.DeliverableUnits(shape, want) > total) conserves = false;
            }
            r.Add(("Deliverable: never promises more units than were withdrawn", conserves, ""));

            return r;
        }
    }
}
