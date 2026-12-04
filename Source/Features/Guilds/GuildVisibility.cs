using System;
using System.Collections.Generic;

namespace KMHServerAddon.Features.Guilds
{
    // One filter shared by every board, so none can drift into its own visibility rule.
    internal static class GuildVisibility
    {
        public const string Public    = "public";
        public const string GuildOnly = "guild_only";
        internal const string NoGuildRefusal = "Join a guild before posting guild-only - nobody else could see it.";

        // Stored as one of the two known values: anything else already read as public, and a free string is persisted.
        public static string Normalize(string visibility)
            => string.Equals((visibility ?? "").Trim(), GuildOnly, StringComparison.OrdinalIgnoreCase) ? GuildOnly : Public;

        // Null means build alone, and every uncertain case returns it, because sharing wrongly leaks a guild-only post.
        public static string SnapshotShareKey(string caller, HashSet<string> ownersOfNonPublic)
        {
            if (string.IsNullOrEmpty(caller)) return null;
            if (ownersOfNonPublic != null && ownersOfNonPublic.Contains(caller)) return null;
            return "g:" + (GuildStore.CurrentGuildOf(caller) ?? "");
        }

        // Who owns a row not shown to everyone. Deliberately coarse and never cached: being wrong shows a hidden post.
        // The caller passes its rows under its own lock.
        internal static HashSet<string> OwnersOfNonPublic<T>(IEnumerable<T> rows, Func<T, string> owner, Func<T, string> visibility) where T : class
        {
            var owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (T r in rows)
            {
                string o = r == null ? null : owner(r);
                if (!string.IsNullOrEmpty(o) && !string.Equals(visibility(r), Public, StringComparison.OrdinalIgnoreCase)) owners.Add(o);
            }
            return owners;
        }

        // Asked before anything is escrowed: a guildless poster's guild-only post would reach nobody.
        internal static string GuildOnlyRefusal(string poster, string visibility)
            => Normalize(visibility) == GuildOnly && string.IsNullOrEmpty(GuildStore.CurrentGuildOf(poster)) ? NoGuildRefusal : null;

        // A poster always sees their own post, whatever its visibility.
        internal static bool Owns(string caller, string poster)
            => !string.IsNullOrEmpty(caller) && string.Equals(poster, caller, StringComparison.OrdinalIgnoreCase);

        // Read before a board takes its own lock, so no board waits on the guild lock while holding one.
        internal sealed class Reach
        {
            private readonly HashSet<string> _guilds;
            private readonly Dictionary<string, string> _posterGuild;

            internal Reach(HashSet<string> guilds, Dictionary<string, string> posterGuild)
            {
                _guilds = guilds;
                _posterGuild = posterGuild;
            }

            // Everything Sees reads besides the post itself, so a reply kept for one reach is never reused under another.
            internal string Fingerprint()
            {
                var parts = new List<string>();
                if (_guilds != null) foreach (string g in _guilds) parts.Add("g\u0001" + g);
                if (_posterGuild != null) foreach (KeyValuePair<string, string> kv in _posterGuild) parts.Add("p\u0001" + kv.Key + "\u0001" + kv.Value);
                parts.Sort(StringComparer.Ordinal);
                return string.Join("\u0002", parts);
            }

            internal bool SeesAs(string caller, string poster, string posterKey, string visibility)
                => Owns(caller, poster) || Sees(poster, posterKey, visibility);

            // A post follows its poster's current guild; an old-save row that names a guild keeps it.
            internal bool Sees(string poster, string posterKey, string visibility)
            {
                if (string.IsNullOrEmpty(visibility) || !string.Equals(visibility, GuildOnly, StringComparison.OrdinalIgnoreCase)) return true;
                string guild = !string.IsNullOrEmpty(posterKey) && !Treasury.TreasuryStore.IsPersonalKey(posterKey) ? posterKey
                             : poster != null && _posterGuild != null && _posterGuild.TryGetValue(poster, out string g) ? g : null;
                return !string.IsNullOrEmpty(guild) && _guilds != null && _guilds.Contains(guild);
            }
        }
    }
}
