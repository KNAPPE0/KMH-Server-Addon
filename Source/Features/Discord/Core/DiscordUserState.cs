using System;
using System.Collections.Generic;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Features.Discord
{
    internal enum DiscordBoard { Showcase, Wtb }

    // Decoration only: LinkedAccountsStore remains the canonical identity map.
    internal static class DiscordUserState
    {
        private static readonly object _lock = new object();
        private static Dictionary<string, UserState> _users
            = new Dictionary<string, UserState>(StringComparer.OrdinalIgnoreCase);

        public class UserState
        {
            public ulong  ShowcaseChannelId        { get; set; } = 0;
            public ulong  ShowcaseMessageId        { get; set; } = 0;
            public string ShowcaseTagline          { get; set; } = "";
            public long   ShowcaseLastUpdatedTicks { get; set; } = 0;

            public ulong  WtbChannelId             { get; set; } = 0;
            public ulong  WtbMessageId             { get; set; } = 0;
            public string WtbTagline               { get; set; } = "";
            public long   WtbLastUpdatedTicks      { get; set; } = 0;
            public List<WtbEntry> WtbEntries       { get; set; } = new List<WtbEntry>();
        }

        public class WtbEntry
        {
            public string ItemDefName        { get; set; } = "";
            public int    MaxQty             { get; set; } = 0;
            public int    MaxUnitPriceSilver { get; set; } = 0;
            public long   AddedUtcTicks      { get; set; } = 0;
        }

        public static void GetBoard(string username, DiscordBoard board, out ulong channelId, out ulong messageId, out string tagline)
        {
            channelId = 0;
            messageId = 0;
            tagline   = "";
            if (string.IsNullOrEmpty(username)) return;
            lock (_lock)
            {
                if (!_users.TryGetValue(username, out UserState s)) return;
                bool sc = board == DiscordBoard.Showcase;
                channelId = sc ? s.ShowcaseChannelId : s.WtbChannelId;
                messageId = sc ? s.ShowcaseMessageId : s.WtbMessageId;
                tagline   = (sc ? s.ShowcaseTagline : s.WtbTagline) ?? "";
            }
        }

        // A zero message id clears the reference; the tagline survives on purpose, for the next post.
        public static void SetBoardRef(string username, DiscordBoard board, ulong channelId, ulong messageId)
            => Change(username, s =>
            {
                long ticks = messageId == 0 ? 0 : DateTime.UtcNow.Ticks;
                if (messageId == 0) channelId = 0;
                if (board == DiscordBoard.Showcase) { s.ShowcaseChannelId = channelId; s.ShowcaseMessageId = messageId; s.ShowcaseLastUpdatedTicks = ticks; }
                else                                { s.WtbChannelId      = channelId; s.WtbMessageId      = messageId; s.WtbLastUpdatedTicks      = ticks; }
                return true;
            }, create: messageId != 0);

        public static void ClearBoardRef(string username, DiscordBoard board) => SetBoardRef(username, board, 0, 0);

        public static void SetBoardTagline(string username, DiscordBoard board, string tagline)
            => Change(username, s =>
            {
                if (board == DiscordBoard.Showcase) s.ShowcaseTagline = tagline ?? "";
                else                                s.WtbTagline      = tagline ?? "";
                return true;
            });

        public static List<WtbEntry> WtbEntries(string username)
        {
            if (string.IsNullOrEmpty(username)) return new List<WtbEntry>();
            lock (_lock)
                return _users.TryGetValue(username, out UserState s) && s.WtbEntries != null
                    ? new List<WtbEntry>(s.WtbEntries) : new List<WtbEntry>();
        }

        // Idempotent: re-adding a defName updates that row rather than adding a second one.
        public static bool AddOrUpdateWtb(string username, string defName, int maxQty, int maxUnitPrice, int maxEntries)
        {
            if (string.IsNullOrEmpty(defName) || maxQty <= 0 || maxUnitPrice <= 0) return false;
            return Change(username, s =>
            {
                if (s.WtbEntries == null) s.WtbEntries = new List<WtbEntry>();
                WtbEntry e = s.WtbEntries.Find(x => x != null && string.Equals(x.ItemDefName, defName, StringComparison.OrdinalIgnoreCase));
                if (e == null)
                {
                    if (s.WtbEntries.Count >= maxEntries) return false;
                    s.WtbEntries.Add(e = new WtbEntry { ItemDefName = defName });
                }
                e.MaxQty             = maxQty;
                e.MaxUnitPriceSilver = maxUnitPrice;
                e.AddedUtcTicks      = DateTime.UtcNow.Ticks;
                return true;
            });
        }

        public static int RemoveWtb(string username, string defName)
        {
            if (string.IsNullOrEmpty(defName)) return 0;
            int removed = 0;
            Change(username, s => (removed = s.WtbEntries?.RemoveAll(e =>
                e != null && string.Equals(e.ItemDefName, defName, StringComparison.OrdinalIgnoreCase)) ?? 0) > 0, create: false);
            return removed;
        }

        public static int ClearWtb(string username)
        {
            int count = 0;
            Change(username, s => { count = s.WtbEntries?.Count ?? 0; s.WtbEntries?.Clear(); return count > 0; }, create: false);
            return count;
        }

        public static List<string> ListUsersWithShowcase()
        {
            List<string> result = new List<string>();
            lock (_lock)
                foreach (KeyValuePair<string, UserState> kv in _users)
                    if (kv.Value.ShowcaseChannelId != 0 && kv.Value.ShowcaseMessageId != 0) result.Add(kv.Key);
            return result;
        }

        // Saved only when the change says it changed something.
        private static bool Change(string username, Func<UserState, bool> change, bool create = true)
        {
            if (string.IsNullOrEmpty(username)) return false;
            bool changed;
            lock (_lock)
            {
                if (!_users.TryGetValue(username, out UserState s))
                {
                    if (!create) return false;
                    _users[username] = s = new UserState();
                }
                changed = change(s);
            }
            if (changed) SaveToDisk();
            return changed;
        }

        public static void LoadFromDisk()
        {
            if (JsonFileStore.TryLoad(KmhDataPaths.DiscordUserStateFile, out PersistedState state) && state?.Users != null)
            {
                lock (_lock)
                {
                    _users = new Dictionary<string, UserState>(state.Users, StringComparer.OrdinalIgnoreCase);
                }
                ServerLog.Diag($"DiscordUserState: loaded state for {state.Users.Count} user(s)");
            }
        }

        public static bool SaveToDisk()
        {
            PersistedState state = new PersistedState();
            long seq;
            lock (_lock)
            {
                state.Users = KmhDeepCopy.Of(new Dictionary<string, UserState>(_users, StringComparer.OrdinalIgnoreCase));
                seq = JsonFileStore.NextSequence();
            }
            return JsonFileStore.Save(KmhDataPaths.DiscordUserStateFile, state, seq);
        }

        private class PersistedState
        {
            public Dictionary<string, UserState> Users { get; set; } = new Dictionary<string, UserState>();
        }
    }
}
