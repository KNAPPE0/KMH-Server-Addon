using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace KMHServerAddon.Items
{
    // What a row of stored goods is made of and how fresh it is, derived from the saved states that will be delivered.
    // Wire-only: set on snapshot copies, never stored, and dropped from anything a client sends.
    public sealed class KmhItemFacts
    {
        [JsonProperty("ingredients", NullValueHandling = NullValueHandling.Ignore)] public List<string> Ingredients { get; set; }

        // Rot progress of the least and most rotten stack in the row; -1 when no stack has a known freshness.
        [JsonProperty("rot_min", DefaultValueHandling = DefaultValueHandling.Ignore)][DefaultValue(-1L)] public long RotMin { get; set; } = -1;
        [JsonProperty("rot_max", DefaultValueHandling = DefaultValueHandling.Ignore)][DefaultValue(-1L)] public long RotMax { get; set; } = -1;
        [JsonProperty("hp_min", DefaultValueHandling = DefaultValueHandling.Ignore)][DefaultValue(-1)] public int HpMin { get; set; } = -1;
        [JsonProperty("hp_max", DefaultValueHandling = DefaultValueHandling.Ignore)][DefaultValue(-1)] public int HpMax { get; set; } = -1;
        // A choice must cover whole lots when identical saved stacks cannot be split.
        [JsonProperty("qty_step", DefaultValueHandling = DefaultValueHandling.Ignore)][DefaultValue(1)] public int QtyStep { get; set; } = 1;

        internal const int MaxIngredients = 24;
        private static readonly Regex DefNameShape = new Regex(@"^[A-Za-z0-9_.\-]{1,128}$", RegexOptions.CultureInvariant);

        private sealed class Blob
        {
            internal static readonly Blob Plain = new Blob { Ingredients = Array.Empty<string>(), Rot = -1 };
            internal string[] Ingredients;
            internal long Rot;   // the item's own saved rotProg; -1 when it has none
        }

        // Per blob instance: blobs never change, and every snapshot re-reads every stack in the vault.
        private static readonly ConditionalWeakTable<string, Blob> Parsed = new ConditionalWeakTable<string, Blob>();

        // Operates only on a pre-grouped vault row or a single marketplace listing.
        // Unrelated callers of Of() need item facts alone, even on old multi-unit gear.
        internal static int QuantityStep(IList<KmhThingPayload> lots)
        {
            if (lots == null || lots.Count == 0 || lots[0] == null) return 1;
            int step = lots[0].StackCount;
            if (step <= 1) return 1;
            foreach (var p in lots)
                if (p == null || p.StackCount != step || KmhPayloadEscrow.IsSplittable(p)) return 1;
            return step;
        }

        internal static KmhItemFacts ForGroup(IList<KmhThingPayload> lots)
        {
            var facts = Of(lots);
            int step = QuantityStep(lots);
            if (step <= 1) return facts;
            facts ??= new KmhItemFacts();
            facts.QtyStep = step;
            return facts;
        }

        public static KmhItemFacts Of(IEnumerable<KmhThingPayload> stacks)
        {
            if (stacks == null) return null;
            List<string> ingredients = null;
            long min = -1, max = -1;
            int hpMin = int.MaxValue, hpMax = -1;
            bool recorded = false;
            foreach (KmhThingPayload p in stacks)
            {
                if (p == null || p.StackCount < 1) continue;
                if (p.HitPoints >= 0 && p.MaxHitPoints > 0)
                {
                    hpMin = Math.Min(hpMin, p.HitPoints);
                    hpMax = Math.Max(hpMax, p.HitPoints);
                }
                Blob b = BlobOf(p.ScribeXml);
                if (b != null)
                    foreach (string d in b.Ingredients)
                    {
                        ingredients = ingredients ?? new List<string>();
                        if (ingredients.Count < MaxIngredients && !ingredients.Contains(d, StringComparer.Ordinal)) ingredients.Add(d);
                    }
                // As delivery sets it: the stored average when known, else the saved state's own (none saved = never rotted).
                long rot = p.RotProgressTicks >= 0 ? p.RotProgressTicks : b != null ? Math.Max(0, b.Rot) : -1;
                recorded |= p.RotProgressTicks >= 0 || (b != null && b.Rot >= 0);
                if (rot < 0) continue;
                min = min < 0 ? rot : Math.Min(min, rot);
                max = Math.Max(max, rot);
            }
            if (ingredients == null && !recorded && hpMax <= hpMin) return null;
            var facts = new KmhItemFacts { Ingredients = ingredients, RotMin = min, RotMax = max };
            if (hpMax > hpMin) { facts.HpMin = hpMin; facts.HpMax = hpMax; }
            return facts;
        }

        // The item's own list only (<kmhthing><t><ingredients>), not one of something it contains; odd names are dropped.
        internal static string[] IngredientsOf(string xml) => BlobOf(xml)?.Ingredients ?? Array.Empty<string>();

        // The item's own saved rotProg (<kmhthing><t><rotProg>); -1 when it saved none.
        internal static long RotOf(string xml) => BlobOf(xml)?.Rot ?? -1;

        private static Blob BlobOf(string xml)
        {
            if (string.IsNullOrEmpty(xml)) return null;
            if (!xml.Contains("<ingredients>") && !xml.Contains("<rotProg>")) return Blob.Plain;
            return Parsed.GetValue(xml, Read);
        }

        private static Blob Read(string xml)
        {
            try
            {
                System.Xml.Linq.XElement t = KmhItemSafety.LoadBlob(xml).Root?.Element("t");
                if (t == null) return Blob.Plain;
                string[] ingredients = t.Element("ingredients")?.Elements("li").Select(e => e.Value.Trim()).Where(d => DefNameShape.IsMatch(d))
                                        .Distinct(StringComparer.Ordinal).Take(MaxIngredients).ToArray() ?? Array.Empty<string>();
                long rot = -1;
                string saved = t.Element("rotProg")?.Value.Trim();
                if (saved != null && double.TryParse(saved, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
                    && !double.IsNaN(v) && !double.IsInfinity(v))
                    rot = (long)Math.Max(0, Math.Min(v, long.MaxValue / 2));
                return new Blob { Ingredients = ingredients, Rot = rot };
            }
            catch (Exception) { return Blob.Plain; }
        }
    }
}
