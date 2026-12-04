using System;
using System.Collections.Generic;

namespace KMHServerAddon.Features.Sites
{
    // Every tier carries the same field set, so an owner reading the config sees one shape rather than four.
    public sealed class SiteOutputTier
    {
        public bool     Enabled              { get; set; } = true;
        public string   Name                 { get; set; } = "";
        public int      MaxAmount            { get; set; } = 50;   // hard cap on amount/cycle for this tier
        public double   CostMultiplier       { get; set; } = 1.0;  // build cost * this
        public double   CycleMultiplier      { get; set; } = 1.0;  // base cycle minutes * this
        public double   MaxSpeedMultiplier   { get; set; } = 3.0;  // ceiling on worker speed-up (cycle time)
        public double   MaxOutputMultiplier  { get; set; } = 2.0;  // ceiling on worker output multiply (amount)
        public bool     AllowAutoClassifiedItems { get; set; } = true; // accept items auto-sorted into this tier
        public string[] AllowedDefNames      { get; set; } = Array.Empty<string>();
        public string[] BlockedDefNames      { get; set; } = Array.Empty<string>();
        public string[] AllowedKeywords      { get; set; } = Array.Empty<string>();
        public string[] BlockedKeywords      { get; set; } = Array.Empty<string>();

        public static SiteOutputTier[] Defaults() => new[]
        {
            new SiteOutputTier
            {
                Name = "Basic", MaxAmount = 50, CostMultiplier = 1.0, CycleMultiplier = 1.0,
                MaxSpeedMultiplier = 2.0, MaxOutputMultiplier = 1.5, AllowAutoClassifiedItems = true,
            },
            new SiteOutputTier
            {
                Name = "Refined", MaxAmount = 25, CostMultiplier = 2.0, CycleMultiplier = 1.5,
                MaxSpeedMultiplier = 1.75, MaxOutputMultiplier = 1.25, AllowAutoClassifiedItems = true,
            },
            new SiteOutputTier
            {
                Name = "Advanced", MaxAmount = 10, CostMultiplier = 5.0, CycleMultiplier = 3.0,
                MaxSpeedMultiplier = 1.5, MaxOutputMultiplier = 1.0, AllowAutoClassifiedItems = true,
            },
            new SiteOutputTier
            {
                // Blocked by default: never a printer for gear, tech, drugs, genes, relics.
                Name = "Crafted/Rare/Tech", Enabled = false, MaxAmount = 1, CostMultiplier = 25.0, CycleMultiplier = 12.0,
                MaxSpeedMultiplier = 1.25, MaxOutputMultiplier = 1.0, AllowAutoClassifiedItems = false,
            },
        };
    }

    // The server is the final authority; the client only previews.
    public struct SiteOutputClass
    {
        public bool   IsAllowed;
        public int    TierNumber;          // 1..4
        public string TierName;
        public string RelevantSkill;
        public int    MaxAmount;
        public double CostMultiplier;
        public double CycleMultiplier;
        public double MaxSpeedMultiplier;
        public double MaxOutputMultiplier;
        public string BlockReason;
        public bool   IsUnknownOrSuspicious;
        public bool   IsExplicitlyAllowed;
        public bool   IsExplicitlyBlocked;
    }

    // Never trusts a client-supplied market value, and an unknown item lands on the configured unknown tier.
    internal static class SiteOutputRules
    {
        private static readonly string[] Tier1Keywords =
        {
            "wood", "hay", "raw", "rice", "corn", "potato", "berry", "berries", "haygrass", "meat", "milk", "egg_",
        };
        private static readonly string[] Tier2Keywords =
        {
            "steel", "cloth", "chemfuel", "leather", "wool", "fur", "block", "brick", "medicineherbal", "kibble",
            "pemmican", "meal", "textile", "cotton", "neutroamine", "chocolate", "insectjelly", "babyfood",
        };
        private static readonly string[] Tier3Keywords =
        {
            // "silver" is deliberately absent - a Site must not print money.
            "plasteel", "uranium", "gold", "jade", "componentindustrial", "medicineindustrial", "smokeleaf", "psychoid",
            "devilstrand", "synthread", "hyperweave",
        };
        // A name-only guess, kept until the catalog classifies the item; the first matching row wins.
        private static readonly (string Skill, string[] Words)[] NameSkills =
        {
            ("Mining",       new[] { "steel", "plasteel", "uranium", "jade", "blocks", "chunk", "gold", "silver" }),
            ("Plants",       new[] { "raw", "corn", "rice", "berry", "hay", "smokeleaf", "psychoid", "cotton", "devilstrand", "wood" }),
            ("Cooking",      new[] { "meal", "food", "kibble", "pemmican", "nutrient" }),
            ("Medicine",     new[] { "medicine", "herbal", "glitter", "penox", "luci" }),
            ("Animals",      new[] { "meat", "leather", "wool", "fur", "skin" }),
            ("Intellectual", new[] { "component", "spacer", "archotech" }),
            ("Construction", new[] { "brick", "concrete" }),
        };

        internal static string SkillByName(string defName)
        {
            string l = (defName ?? "").ToLowerInvariant();
            foreach ((string skill, string[] words) in NameSkills)
                foreach (string w in words) if (l.Contains(w)) return skill;
            return "Crafting";
        }

        // Force tier 4 unless an explicit allow already pinned the item.
        private static readonly string[] BlockedMarkers =
        {
            "techprint", "techprof", "subpersona", "persona", "aicore", "aipersona", "archotech", "bionic", "implant",
            "gun_", "bow_", "weapon", "meleeweapon", "apparel_", "armor", "power_", "ammo", "shell_", "relic", "artifact",
            "book", "textbook", "schematic", "gene", "xenogerm", "genepack", "endogene", "generemover", "luciferium",
            "minified", "wornbycorpse", "corpse_", "megasloth", "thrumbo", "eltex", "psytrainer", "neurotrainer",
            "componentspacer", "reinforcedbarrel", "glitterworld", "ultratech", "medicineultratech", "warhead",
            "missile", "nuclear", "plutonium", "fuelrod", "reactor", "powercore", "permit", "nameplate",
            "orbital", "tornado", "targeter", "shield", "flake", "yayo", "gojuice", "wakeup", "joint",
        };

        // Keywords never bypass the complex-item pre-filter; value is unused, as here it is still the client's figure.
        public static SiteOutputClass Classify(string defName, string label)
        {
            SitesConfig cfg = SitesConfig.Current;
            SiteOutputTier[] tiers = Tiers(cfg);   // resolved once: a malformed config hands back a fresh array per call
            string def = (defName ?? "").Trim();
            string lbl = (label ?? "").Trim();
            string kw  = (def + " " + lbl).ToLowerInvariant();   // owner keywords may still name a label
            string dkw = def.ToLowerInvariant();                  // built-in rules: the label is whichever language arrived first

            SiteOutputClass r = new SiteOutputClass
            {
                RelevantSkill = SkillByName(def),
                TierNumber = ClampTier(cfg.Output.DefaultUnknownTier),
            };

            // Money, whatever any rule or label says.
            if (string.Equals(def.Split('|')[0], "Silver", StringComparison.OrdinalIgnoreCase))
            {
                r.TierNumber = 4; r.IsExplicitlyBlocked = true;
                return Finalize(r, cfg, allowedFlagFromTier: false, blockReason: "a Site can't produce silver");
            }

            foreach (SiteOutputTier t in tiers)
                if (MatchesNameOrLabel(def, lbl, t.BlockedDefNames) || MatchesKeyword(kw, t.BlockedKeywords))
                {
                    r.TierNumber = 4; r.IsExplicitlyBlocked = true;
                    return Finalize(r, cfg, allowedFlagFromTier: false, blockReason: "blocked by server rules");
                }

            // An exact allow may override the complex-item pre-filter only by defName; a label or keyword allow must not.
            int tierIdx = -1; bool exactAllow = false, keywordAllow = false, defAllow = false;
            for (int i = 0; i < tiers.Length; i++)
                if (MatchesNameOrLabel(def, lbl, tiers[i].AllowedDefNames))
                { tierIdx = i; exactAllow = true; defAllow = MatchesNameOrLabel(def, "", tiers[i].AllowedDefNames); break; }
            if (tierIdx < 0)
                for (int i = 0; i < tiers.Length; i++)
                    if (MatchesKeyword(kw, tiers[i].AllowedKeywords)) { tierIdx = i; keywordAllow = true; break; }
            bool explicitAllow = exactAllow || keywordAllow;

            // Overridable only when the owner opted in AND the target tier is enabled and within the server max.
            if (!Items.KmhItemSafety.IsAllowedSiteOutput(def, out string hardReason))
            {
                int idx = tierIdx >= 0 ? tierIdx : ClampTier(cfg.Output.DefaultUnknownTier) - 1;
                SiteOutputTier tt = tiers[idx];
                bool canOverride = defAllow && cfg.Output.AllowExplicitComplex && tt.Enabled
                                   && (idx + 1) <= ClampTier(cfg.Output.MaxAllowedTier);
                if (!canOverride)
                {
                    r.TierNumber = 4; r.IsUnknownOrSuspicious = true;
                    return Finalize(r, cfg, allowedFlagFromTier: false, blockReason: hardReason);
                }
                // Classified on every catalog pass and every cycle, so the owner hears it once per item, not per call.
                Diagnostics.ServerLog.WarnOnce("site-complex:" + def, $"Sites: COMPLEX output '{def}' ({lbl}) allowed by exact allowlist + Output.AllowExplicitComplex (tier {idx + 1}) - owner opted in.");
                r.TierNumber = idx + 1; r.IsExplicitlyAllowed = true;
                return Finalize(r, cfg, allowedFlagFromTier: true, blockReason: null);
            }

            if (tierIdx < 0 && MatchesKeyword(dkw, BlockedMarkers))
            {
                r.TierNumber = 4; r.IsUnknownOrSuspicious = true;
                return Finalize(r, cfg, allowedFlagFromTier: false, blockReason: "rare/tech/crafted item - not a basic resource");
            }

            // Highest tier first, so plasteel is not read as steel.
            if (tierIdx < 0)
            {
                if      (MatchesKeyword(dkw, Tier3Keywords)) tierIdx = 2;
                else if (MatchesKeyword(dkw, Tier2Keywords)) tierIdx = 1;
                else if (MatchesKeyword(dkw, Tier1Keywords)) tierIdx = 0;
            }

            bool unknown = tierIdx < 0;
            if (unknown) tierIdx = ClampTier(cfg.Output.DefaultUnknownTier) - 1;

            r.TierNumber = tierIdx + 1;
            r.IsExplicitlyAllowed = explicitAllow;
            r.IsUnknownOrSuspicious = unknown;

            SiteOutputTier tier = tiers[tierIdx];
            bool autoAllowed = explicitAllow || (tier.AllowAutoClassifiedItems && !unknown);
            string reason = (unknown && !explicitAllow) ? "unknown item - not on an allowed tier" : null;
            return Finalize(r, cfg, autoAllowed, reason);
        }

        private static SiteOutputClass Finalize(SiteOutputClass r, SitesConfig cfg, bool allowedFlagFromTier, string blockReason)
        {
            int idx = ClampTier(r.TierNumber) - 1;
            SiteOutputTier tier = Tiers(cfg)[idx];
            r.TierNumber          = idx + 1;
            r.TierName            = string.IsNullOrEmpty(tier.Name) ? $"Tier {idx + 1}" : tier.Name;
            r.MaxAmount           = Math.Max(1, tier.MaxAmount);
            r.CostMultiplier      = tier.CostMultiplier <= 0 ? 1.0 : tier.CostMultiplier;
            r.CycleMultiplier     = tier.CycleMultiplier <= 0 ? 1.0 : tier.CycleMultiplier;
            r.MaxSpeedMultiplier  = Math.Max(1.0, tier.MaxSpeedMultiplier);
            // Tier 4 never multiplies output, whatever the config says.
            r.MaxOutputMultiplier = r.TierNumber >= 4 ? 1.0 : Math.Max(1.0, tier.MaxOutputMultiplier);

            bool tierEnabled  = tier.Enabled;
            bool underMaxTier = r.TierNumber <= ClampTier(cfg.Output.MaxAllowedTier);
            r.IsAllowed = allowedFlagFromTier && tierEnabled && underMaxTier && string.IsNullOrEmpty(blockReason);

            if (!r.IsAllowed && string.IsNullOrEmpty(blockReason))
            {
                if (!tierEnabled)       blockReason = $"{r.TierName} outputs are disabled on this server.";
                else if (!underMaxTier) blockReason = $"{r.TierName} exceeds this server's max site-output tier.";
                else                    blockReason = "That item can't be produced by a site here.";
            }
            r.BlockReason = r.IsAllowed ? "" : blockReason;
            return r;
        }

        private static SiteOutputTier[] Tiers(SitesConfig cfg)
        {
            SiteOutputTier[] t = cfg.Output.Tiers;
            if (t == null || t.Length < 4) return SiteOutputTier.Defaults();  // defensive: always 4 tiers
            return t;
        }

        private static int ClampTier(int t) => t < 1 ? 1 : (t > 4 ? 4 : t);

        // Exact only, never a partial, so an owner's entry cannot widen itself into neighbouring defNames.
        private static bool MatchesNameOrLabel(string def, string label, string[] entries)
        {
            if (entries == null) return false;
            foreach (string e in entries)
            {
                if (string.IsNullOrEmpty(e)) continue;
                if (string.Equals(e, def, StringComparison.OrdinalIgnoreCase)) return true;
                if (!string.IsNullOrEmpty(label) && string.Equals(e, label, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static bool MatchesKeyword(string lower, string[] keywords)
        {
            if (keywords == null) return false;
            foreach (string k in keywords)
                if (!string.IsNullOrEmpty(k) && lower.Contains(k.ToLowerInvariant())) return true;
            return false;
        }
    }
}
