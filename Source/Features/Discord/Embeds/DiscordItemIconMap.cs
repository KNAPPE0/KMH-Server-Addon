namespace KMHServerAddon.Features.Discord
{
    // A substring heuristic rather than a def lookup, because the server never loads RimWorld's DefDatabase.
    internal static class DiscordItemIconMap
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _cache
            = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);

        public static string EmojiFor(string defName)
        {
            if (string.IsNullOrEmpty(defName)) return "📦";
            if (_cache.TryGetValue(defName, out string cached)) return cached;
            string computed = Compute(defName);
            // Only real def names are cached: !kmh-compare passes whatever a Discord user typed.
            if (!Util.KmhSafe.IsDefName(defName)) return computed;
            if (_cache.Count >= MaxCached) _cache.Clear();
            _cache.TryAdd(defName, computed);
            return computed;
        }

        internal const int MaxCached = 4096;
        internal static int CachedForTest => _cache.Count;

        private static string Compute(string defName)
        {
            string lower = defName.ToLowerInvariant();

            if (lower.Contains("silver"))                                                 return "🪙";
            if (lower.Contains("gold"))                                                   return "🥇";
            if (lower.Contains("jade"))                                                   return "💚";
            if (lower.Contains("luci"))                                                   return "💊";
            if (lower.Contains("medicine") || lower.Contains("herbal"))                   return "💊";

            if (lower.Contains("steel") || lower.Contains("plasteel")
             || lower.Contains("uranium"))                                                return "⚙";
            if (lower.Contains("wood")   || lower.Contains("log"))                        return "🪵";
            if (lower.Contains("blocks") || lower.Contains("brick")
             || lower.Contains("concrete") || lower.Contains("chunk"))                    return "🧱";
            if (lower.Contains("component"))                                              return "🔧";

            if (lower.Contains("meat"))                                                   return "🥩";
            if (lower.Contains("meal")   || lower.Contains("food"))                       return "🍱";
            if (lower.Contains("kibble"))                                                 return "🥣";
            if (lower.Contains("rice")   || lower.Contains("corn")
             || lower.Contains("berry")  || lower.Contains("hay")
             || lower.Contains("raw"))                                                    return "🌾";

            if (lower.Contains("smokeleaf"))                                              return "🌿";
            if (lower.Contains("psychoid"))                                               return "🍃";
            if (lower.Contains("alcohol") || lower.Contains("beer")
             || lower.Contains("ambrosia"))                                               return "🍺";
            if (lower.Contains("yayo")    || lower.Contains("flake"))                     return "❄";

            if (lower.Contains("cloth")   || lower.Contains("synthread")
             || lower.Contains("hyperweave") || lower.Contains("devilstrand"))            return "🧵";
            if (lower.Contains("leather") || lower.Contains("wool")
             || lower.Contains("fur")     || lower.Contains("skin"))                      return "🦊";

            if (lower.Contains("rifle")   || lower.Contains("gun")
             || lower.Contains("pistol")  || lower.Contains("smg")
             || lower.Contains("shotgun"))                                                return "🔫";
            if (lower.Contains("sword")   || lower.Contains("blade")
             || lower.Contains("axe")     || lower.Contains("club")
             || lower.Contains("knife"))                                                  return "🗡";
            if (lower.Contains("bow")     || lower.Contains("arrow"))                     return "🏹";
            if (lower.Contains("armor")   || lower.Contains("vest")
             || lower.Contains("helmet")  || lower.Contains("shield"))                    return "🛡";

            if (lower.Contains("spacer")  || lower.Contains("archotech")
             || lower.Contains("ai")      || lower.Contains("techprof"))                  return "🛰";

            if (lower.Contains("chemfuel") || lower.Contains("fuel"))                     return "⛽";

            return "📦";
        }
    }
}
