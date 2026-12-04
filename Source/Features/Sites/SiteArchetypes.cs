using System;

namespace KMHServerAddon.Features.Sites
{
    // Defaults and identity; an archetype's only production effect is the perk the catalog shows (SiteArchetypeRegistry).
    internal static class SiteArchetypes
    {
        public const string Custom    = Dto.SiteEntry.ArchetypeCustom;
        public const string Farmland  = Dto.SiteEntry.ArchetypeFarmland;
        public const string Quarry    = Dto.SiteEntry.ArchetypeQuarry;
        public const string Woodland  = Dto.SiteEntry.ArchetypeWoodland;
        public const string Roadworks = Dto.SiteEntry.ArchetypeRoadworks;
        public const string Ranch     = Dto.SiteEntry.ArchetypeRanch;

        public static readonly string[] All = { Custom, Farmland, Quarry, Woodland, Ranch, Roadworks };

        // A value from a newer build degrades to Custom, not to a built-in whose rules this build would guess at.
        public static string Normalize(string archetype) => Util.KmhVocabulary.Canonical(archetype, All, Custom);

        // The registry is the one table of archetypes. Null for Custom: that archetype keeps the site's configured skill.
        public static string DefaultSkillFor(string archetype) => SiteArchetypeRegistry.Get(Normalize(archetype)).WorkerSkill;
    }
}
