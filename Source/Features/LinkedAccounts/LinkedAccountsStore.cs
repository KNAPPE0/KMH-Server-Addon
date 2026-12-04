using System;
using System.Collections.Generic;
using KMHServerAddon.Features.LinkedAccounts.Dto;
using KMHServerAddon.Persistence;
using Newtonsoft.Json;

namespace KMHServerAddon.Features.LinkedAccounts
{
    // One RWT account's Discord as Global answered it after the player approved this server; consent is this server's own.
    internal sealed class GlobalDiscordLink
    {
        public const string Pending = "pending", Accepted = "accepted", Declined = "declined";

        [JsonProperty("global_id")]        public string GlobalId { get; set; } = "";
        [JsonProperty("discord_id")]       public string DiscordId { get; set; } = "";
        [JsonProperty("discord_username")] public string DiscordUsername { get; set; } = "";
        // Proof this game account is played by GlobalId: the last v2 ticket that player presented here. Never a lookup.
        [JsonProperty("account_verified_at_unix")] public long AccountVerifiedAtUnix { get; set; }
        // The last time Global confirmed DiscordId for that player on this server.
        [JsonProperty("discord_checked_at_unix")]  public long DiscordCheckedAtUnix { get; set; }
        [JsonProperty("consent")]          public string Consent { get; set; } = Pending;
        // Global stopped vouching for it here; kept, with any legacy link it governs, but used by nothing until accepted again.
        [JsonProperty("suspended_at_unix")] public long SuspendedAtUnix { get; set; }

        [JsonIgnore] public ulong Snowflake => ulong.TryParse(DiscordId, out ulong v) ? v : 0;
        [JsonIgnore] public bool  IsAccepted => Consent == Accepted;
        [JsonIgnore] public bool  IsSuspended => SuspendedAtUnix != 0;

        public GlobalDiscordLink Copy() => (GlobalDiscordLink)MemberwiseClone();
    }

    // Ids stay server-only and are what authenticates a mutation; the wire snapshot carries display names for UI only.
    internal static class LinkedAccountsStore
    {
        internal const int CurrentSchema = 2;

        private static readonly object _lock = new object();
        private static Dictionary<string, string> _links
            = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, ulong> _ids
            = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, GlobalDiscordLink> _global
            = new Dictionary<string, GlobalDiscordLink>(StringComparer.OrdinalIgnoreCase);

        // The v1 file as read, until a copy of it is on disk; no v2 write happens before that copy.
        private static string _v1Text;

        public static int Count { get { lock (_lock) return _links.Count; } }

        public static LinkedAccountsSnapshot BuildSnapshot()
        {
            lock (_lock)
            {
                return new LinkedAccountsSnapshot
                {
                    Links = new Dictionary<string, string>(_links, StringComparer.OrdinalIgnoreCase),
                };
            }
        }

        // A player's own accepted Global link joins their copy only, so others still see only code links; most players share one object.
        public static LinkedAccountsSnapshot WithOwnGlobalLink(LinkedAccountsSnapshot shared, string username)
        {
            if (shared == null || string.IsNullOrEmpty(username) || shared.Links.ContainsKey(username)) return shared;
            GlobalDiscordLink g = GlobalLinkFor(username);
            if (g == null || !g.IsAccepted || g.IsSuspended) return shared;
            string name = DiscordIdentity.ShowName(g.DiscordUsername);
            var own = new LinkedAccountsSnapshot { Links = new Dictionary<string, string>(shared.Links, StringComparer.OrdinalIgnoreCase) };
            own.Links[username] = name.Length > 0 ? name : "Discord";
            return own;
        }

        // One snowflake, one username, or dictionary order decides which account acts. A 0 id is a legacy caller.
        public static bool SetLink(string username, string discordName, ulong discordId, out string refusal)
        {
            refusal = "";
            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(discordName))
            { refusal = "No username or Discord name."; return false; }

            bool hadName, hadId;
            string oldName;
            ulong oldId;
            lock (_lock)
            {
                bool viaGlobal = false;
                string holder = discordId == 0 ? null : HolderLocked(username, discordId, out viaGlobal);
                if (holder != null)
                {
                    refusal = viaGlobal
                        ? $"That Discord account is already used by '{holder}' through its Colony Nexus Global link. Unlink there first."
                        : $"That Discord account is already linked to '{holder}' with a link code. Unlink there first.";
                    return false;
                }

                hadName = _links.TryGetValue(username, out oldName);
                hadId = _ids.TryGetValue(username, out oldId);
                _links[username] = discordName;
                if (discordId != 0) _ids[username] = discordId;
                else                _ids.Remove(username);
            }

            // A link nobody wrote down is a link the next restart does not have, so the caller is told.
            if (!SaveToDisk())
            {
                // Back to what disk still holds: a failed re-link must not drop the existing link.
                lock (_lock)
                {
                    if (hadName) _links[username] = oldName; else _links.Remove(username);
                    if (hadId) _ids[username] = oldId; else _ids.Remove(username);
                }
                refusal = "The server could not record that link - nothing was changed. Try again shortly.";
                return false;
            }
            Extensibility.KmhEventBus.Instance.RaisePlayerLinked(new KMH.Sdk.Server.Events.PlayerLinkedEvent { Username = username, DiscordDisplay = discordName, DiscordId = discordId });
            return true;
        }

        // An unlink takes effect at once even if it could not be written: the periodic flush retries, and false
        // tells the caller to say a restart before then would bring the link back.
        // A verified link is declined rather than dropped, so the next join does not ask again what was just refused.
        public static bool Unlink(string username)
        {
            if (string.IsNullOrEmpty(username)) return true;
            string previousDisplay = null;
            ulong  previousId      = 0;
            lock (_lock)
            {
                _links.TryGetValue(username, out previousDisplay);
                _ids.TryGetValue(username, out previousId);
                _links.Remove(username);
                _ids.Remove(username);
                if (_global.TryGetValue(username, out GlobalDiscordLink g))
                {
                    g.Consent = GlobalDiscordLink.Declined;
                    g.DiscordId = ""; g.DiscordUsername = ""; g.DiscordCheckedAtUnix = 0; g.SuspendedAtUnix = 0;
                }
            }
            bool saved = SaveToDisk();
            if (!saved)
                Diagnostics.ServerLog.Warn($"LinkedAccounts: unlinked '{username}' but LinkedAccounts.json could not be written; the next flush retries.");
            Extensibility.KmhEventBus.Instance.RaisePlayerUnlinked(new KMH.Sdk.Server.Events.PlayerUnlinkedEvent { Username = username, PreviousDiscordDisplay = previousDisplay ?? "", DiscordId = previousId });
            return saved;
        }

        internal const string UnlinkNotSavedNote =
            " It could not be saved yet. Colony Nexus keeps retrying, but a restart before that succeeds would bring the link back.";

        // Legacy links carry no snowflake, and there is no Discord member to reconcile one against.
        public static List<KeyValuePair<string, ulong>> AllLinked()
        {
            lock (_lock)
            {
                List<KeyValuePair<string, ulong>> outList = new List<KeyValuePair<string, ulong>>(_ids.Count);
                foreach (KeyValuePair<string, ulong> kv in _ids)
                    if (kv.Value != 0) outList.Add(kv);
                return outList;
            }
        }

        public static bool IsLinked(string username)
        {
            if (string.IsNullOrEmpty(username)) return false;
            lock (_lock) { return _links.ContainsKey(username); }
        }

        public static bool TryGetLink(string username, out string display)
        {
            display = null;
            if (string.IsNullOrEmpty(username)) return false;
            lock (_lock) { return _links.TryGetValue(username, out display); }
        }

        // The legacy half only; anything acting as a player asks DiscordIdentity, which also weighs the verified link.
        // Snowflake only, as display names are attacker-settable; a duplicate refuses instead of letting order pick.
        public static string FindUsernameByDiscordId(ulong discordId)
        {
            if (discordId == 0) return null;
            string found = null;
            lock (_lock)
                foreach (KeyValuePair<string, ulong> kv in _ids)
                {
                    if (kv.Value != discordId) continue;
                    if (found != null)
                    {
                        Diagnostics.ServerLog.Error(
                            $"LinkedAccounts: Discord id {discordId} is linked to more than one username " +
                            $"('{found}' and '{kv.Key}'). Refusing to act as either - unlink one with 'kmh unlink <name>'.");
                        return null;
                    }
                    found = kv.Key;
                }
            return found;
        }

        public static ulong DiscordIdFor(string username)
        {
            if (string.IsNullOrEmpty(username)) return 0;
            lock (_lock) { return _ids.TryGetValue(username, out ulong id) ? id : 0; }
        }

        public static GlobalDiscordLink GlobalLinkFor(string username)
        {
            if (string.IsNullOrEmpty(username)) return null;
            lock (_lock) return _global.TryGetValue(username, out GlobalDiscordLink g) ? g.Copy() : null;
        }

        public static List<KeyValuePair<string, GlobalDiscordLink>> GlobalLinksNaming(ulong discordId)
        {
            var outList = new List<KeyValuePair<string, GlobalDiscordLink>>();
            if (discordId == 0) return outList;
            lock (_lock)
                foreach (KeyValuePair<string, GlobalDiscordLink> kv in _global)
                    if (kv.Value.Snowflake == discordId) outList.Add(new KeyValuePair<string, GlobalDiscordLink>(kv.Key, kv.Value.Copy()));
            return outList;
        }

        public static List<KeyValuePair<string, GlobalDiscordLink>> AllGlobalLinks()
        {
            var outList = new List<KeyValuePair<string, GlobalDiscordLink>>();
            lock (_lock)
                foreach (KeyValuePair<string, GlobalDiscordLink> kv in _global)
                    outList.Add(new KeyValuePair<string, GlobalDiscordLink>(kv.Key, kv.Value.Copy()));
            return outList;
        }

        // Null clears it. A write the disk refused is rolled back, so memory never holds a consent the restart loses.
        public static bool SetGlobalLink(string username, GlobalDiscordLink link)
        {
            if (string.IsNullOrEmpty(username)) return false;
            GlobalDiscordLink old;
            lock (_lock)
            {
                _global.TryGetValue(username, out old);
                if (link == null) _global.Remove(username);
                else _global[username] = link.Copy();
            }
            if (SaveToDisk()) return true;
            lock (_lock)
            {
                if (old == null) _global.Remove(username);
                else _global[username] = old;
            }
            return false;
        }

        // Only the record's own Global player can clear it; a legacy link naming its Discord goes in the same write.
        public static bool ClearGlobalLink(string username, string globalId, out bool legacyDropped)
        {
            legacyDropped = false;
            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(globalId)) return false;
            GlobalDiscordLink old;
            lock (_lock)
            {
                if (!_global.TryGetValue(username, out old) || old.GlobalId != globalId) return false;
                _global.Remove(username);
            }
            return CommitLegacyChange(username, old.Snowflake, keep: false, old, out legacyDropped);
        }

        // Accepting names this account's one Discord: a legacy link to another id goes in the same write, one to this id
        // stays and is governed by the verified link from now on. Refused, naming the holder, while another account has it.
        public static bool AcceptGlobalLink(string username, GlobalDiscordLink link, out bool legacyDropped, out string heldBy, out bool heldViaGlobal)
            => AcceptGlobalLink(username, link, out legacyDropped, out heldBy, out heldViaGlobal, out _);

        // Global holds one player per Discord account, so its fresh answer for this player makes another player's verified
        // link to the same Discord stale: that one is paused in the same write rather than blocking (A5).
        public static bool AcceptGlobalLink(string username, GlobalDiscordLink link, out bool legacyDropped, out string heldBy, out bool heldViaGlobal,
                                            out List<string> superseded)
        {
            legacyDropped = false; heldBy = null; heldViaGlobal = false; superseded = new List<string>();
            if (string.IsNullOrEmpty(username) || link == null || !link.IsAccepted || link.Snowflake == 0) return false;
            GlobalDiscordLink old;
            var stale = new Dictionary<string, GlobalDiscordLink>(StringComparer.OrdinalIgnoreCase);
            lock (_lock)
            {
                heldBy = HolderLocked(username, link.Snowflake, link.GlobalId, stale, out heldViaGlobal);
                if (heldBy != null) return false;
                foreach (KeyValuePair<string, GlobalDiscordLink> kv in stale)
                    if (!_global[kv.Key].IsSuspended) _global[kv.Key].SuspendedAtUnix = Math.Max(1, link.DiscordCheckedAtUnix);
                _global.TryGetValue(username, out old);
                _global[username] = link.Copy();
            }
            if (CommitLegacyChange(username, link.Snowflake, keep: true, old, out legacyDropped))
            {
                superseded.AddRange(stale.Keys);
                return true;
            }
            lock (_lock) foreach (KeyValuePair<string, GlobalDiscordLink> kv in stale) _global[kv.Key] = kv.Value;
            return false;
        }

        // Another account holding discordId, on either side; read under the lock so the check and its write stay together.
        private static string HolderLocked(string username, ulong discordId, out bool viaGlobal)
            => HolderLocked(username, discordId, null, null, out viaGlobal);

        // With acceptingGlobalId, another Global player's verified link is collected as stale instead, and a legacy link that
        // link governs (same account, same Discord) goes with it rather than holding the Discord on its own.
        private static string HolderLocked(string username, ulong discordId, string acceptingGlobalId,
                                           Dictionary<string, GlobalDiscordLink> stale, out bool viaGlobal)
        {
            viaGlobal = false;
            foreach (KeyValuePair<string, GlobalDiscordLink> kv in _global)
                if (kv.Value.IsAccepted && kv.Value.Snowflake == discordId && !string.Equals(kv.Key, username, StringComparison.OrdinalIgnoreCase))
                {
                    if (stale != null && !string.IsNullOrEmpty(acceptingGlobalId) && kv.Value.GlobalId.Length > 0
                        && kv.Value.GlobalId != acceptingGlobalId)
                    {
                        stale[kv.Key] = kv.Value.Copy();
                        continue;
                    }
                    viaGlobal = true;
                    return kv.Key;
                }
            foreach (KeyValuePair<string, ulong> kv in _ids)
                if (kv.Value == discordId && !string.Equals(kv.Key, username, StringComparison.OrdinalIgnoreCase)
                    && (stale == null || !stale.ContainsKey(kv.Key))) return kv.Key;
            return null;
        }

        // Every account naming discordId on either side, paused and governed links included.
        public static List<string> AccountsNaming(ulong discordId)
        {
            var names = new List<string>();
            if (discordId == 0) return names;
            lock (_lock)
            {
                foreach (KeyValuePair<string, GlobalDiscordLink> kv in _global)
                    if (kv.Value.Snowflake == discordId) names.Add(kv.Key);
                foreach (KeyValuePair<string, ulong> kv in _ids)
                    if (kv.Value == discordId && !names.Exists(n => string.Equals(n, kv.Key, StringComparison.OrdinalIgnoreCase))) names.Add(kv.Key);
            }
            return names;
        }

        // keep: drop a legacy link that differs from discordId; otherwise drop one that equals it. Rolled back as a whole.
        private static bool CommitLegacyChange(string username, ulong discordId, bool keep, GlobalDiscordLink previous, out bool legacyDropped)
        {
            legacyDropped = false;
            string oldName = null;
            ulong oldId = 0;
            bool hadName = false;
            lock (_lock)
            {
                if (_ids.TryGetValue(username, out oldId) && oldId != 0 && (keep ? oldId != discordId : oldId == discordId && discordId != 0))
                {
                    hadName = _links.TryGetValue(username, out oldName);
                    _ids.Remove(username);
                    _links.Remove(username);
                    legacyDropped = true;
                }
            }
            if (SaveToDisk())
            {
                if (legacyDropped)
                    Extensibility.KmhEventBus.Instance.RaisePlayerUnlinked(new KMH.Sdk.Server.Events.PlayerUnlinkedEvent { Username = username, PreviousDiscordDisplay = oldName ?? "", DiscordId = oldId });
                return true;
            }
            lock (_lock)
            {
                if (previous == null) _global.Remove(username); else _global[username] = previous;
                if (legacyDropped)
                {
                    _ids[username] = oldId;
                    if (hadName) _links[username] = oldName;
                }
            }
            legacyDropped = false;
            return false;
        }

        // A ticket from the record's own player proves the account again; nothing else may move this time.
        public static bool MarkAccountVerified(string username, string globalId, long atUnix)
            => Touch(username, globalId, 0, g => { if (atUnix <= g.AccountVerifiedAtUnix) return false; g.AccountVerifiedAtUnix = atUnix; return true; });

        // Global confirmed the same Discord for the same player; the account proof is left as it was.
        public static bool MarkDiscordChecked(string username, string globalId, ulong discordId, long atUnix, string discordUsername)
            => Touch(username, globalId, discordId, g =>
            {
                if (atUnix <= g.DiscordCheckedAtUnix) return false;
                g.DiscordCheckedAtUnix = atUnix;
                if (!string.IsNullOrEmpty(discordUsername)) g.DiscordUsername = discordUsername;
                return true;
            });

        // Global's answer stopped vouching for this exact link; only a new acceptance or the player's own ticket ends it.
        public static bool SuspendGlobalLink(string username, string globalId, ulong discordId, long atUnix)
            => Touch(username, globalId, discordId, g => { if (g.IsSuspended) return false; g.SuspendedAtUnix = atUnix; return true; });

        private static bool Touch(string username, string globalId, ulong discordId, Func<GlobalDiscordLink, bool> change)
        {
            if (string.IsNullOrEmpty(username)) return false;
            GlobalDiscordLink before;
            lock (_lock)
            {
                if (!_global.TryGetValue(username, out GlobalDiscordLink g) || !g.IsAccepted || g.GlobalId != globalId
                    || (discordId != 0 && g.Snowflake != discordId)) return false;
                before = g.Copy();
                if (!change(g)) return true;
            }
            if (SaveToDisk()) return true;
            lock (_lock) _global[username] = before;
            return false;
        }

        public static void LoadFromDisk()
        {
            string path = KmhDataPaths.LinkedAccountsFile;
            if (JsonFileStore.TryLoad(path, out PersistedState state) && state?.Links != null)
            {
                lock (_lock)
                {
                    _links = new Dictionary<string, string>(state.Links, StringComparer.OrdinalIgnoreCase);
                    _ids   = state.DiscordIds != null
                        ? new Dictionary<string, ulong>(state.DiscordIds, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
                    _global = new Dictionary<string, GlobalDiscordLink>(StringComparer.OrdinalIgnoreCase);
                    if (state.GlobalLinks != null)
                        foreach (KeyValuePair<string, GlobalDiscordLink> kv in state.GlobalLinks)
                            if (kv.Value != null && !string.IsNullOrEmpty(kv.Key)) _global[kv.Key] = kv.Value;
                }
                Diagnostics.ServerLog.Diag(
                    $"LinkedAccounts: loaded {state.Links.Count} link(s) from disk " +
                    $"({_ids.Count} with snowflake id, {_global.Count} verified)");
                ReportDuplicateIds();
                if (state.SchemaVersion < CurrentSchema) UpgradeSchema(path);
            }
        }

        // Idempotent: a v2 file never reaches here, and a failed copy leaves the v1 file exactly as it was.
        private static void UpgradeSchema(string path)
        {
            string text;
            try { text = System.IO.File.ReadAllText(path); }
            catch (Exception ex)
            {
                Diagnostics.ServerLog.Warn($"LinkedAccounts: could not read LinkedAccounts.json to back it up before the schema upgrade ({ex.Message}); it stays at v1 for now.");
                return;
            }
            lock (_lock) _v1Text = text;
            if (SaveToDisk())
                Diagnostics.ServerLog.Info($"LinkedAccounts: upgraded LinkedAccounts.json to schema v{CurrentSchema}; the v1 file is kept beside it.");
        }

        internal const string BackupPrefix = "LinkedAccounts.v1-";

        private static bool BackUpV1Locked(string path)
        {
            if (_v1Text == null) return true;
            string backup = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path) ?? "",
                                                   $"{BackupPrefix}{DateTime.UtcNow:yyyyMMddHHmmss}.json");
            if (System.IO.File.Exists(backup) || JsonFileStore.SaveText(backup, _v1Text, JsonFileStore.NextSequence()))
            {
                _v1Text = null;
                return true;
            }
            Diagnostics.ServerLog.Warn("LinkedAccounts: the v1 backup could not be written, so LinkedAccounts.json is not rewritten yet.");
            return false;
        }

        // Naming a pre-rule duplicate is the whole job; deleting one at boot would pick a winner without being asked.
        private static void ReportDuplicateIds()
        {
            var byId = new Dictionary<ulong, List<string>>();
            lock (_lock)
                foreach (KeyValuePair<string, ulong> kv in _ids)
                {
                    if (kv.Value == 0) continue;
                    if (!byId.TryGetValue(kv.Value, out List<string> names)) byId[kv.Value] = names = new List<string>();
                    names.Add(kv.Key);
                }

            foreach (KeyValuePair<ulong, List<string>> kv in byId)
            {
                if (kv.Value.Count < 2) continue;
                kv.Value.Sort(StringComparer.OrdinalIgnoreCase);   // reported the same way on every boot
                Diagnostics.ServerLog.Error(
                    $"LinkedAccounts: Discord id {kv.Key} is linked to {kv.Value.Count} usernames " +
                    $"({string.Join(", ", kv.Value)}). That identity is refused until an admin unlinks all but one.");
            }
        }

        public static bool SaveToDisk()
        {
            string path = KmhDataPaths.LinkedAccountsFile;
            PersistedState state = new PersistedState { SchemaVersion = CurrentSchema };
            long seq;
            lock (_lock)
            {
                if (!BackUpV1Locked(path)) return false;
                state.Links       = new Dictionary<string, string>(_links, StringComparer.OrdinalIgnoreCase);
                state.DiscordIds  = new Dictionary<string, ulong>(_ids,    StringComparer.OrdinalIgnoreCase);
                state.GlobalLinks = new Dictionary<string, GlobalDiscordLink>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, GlobalDiscordLink> kv in _global) state.GlobalLinks[kv.Key] = kv.Value.Copy();
                seq = JsonFileStore.NextSequence();
            }
            return JsonFileStore.Save(path, state, seq);
        }

        internal static void ResetForTest()
        {
            lock (_lock) { _links.Clear(); _ids.Clear(); _global.Clear(); _v1Text = null; }
        }

        internal sealed class TestState
        {
            public Dictionary<string, string> Links;
            public Dictionary<string, ulong> Ids;
            public Dictionary<string, GlobalDiscordLink> Global;
        }

        internal static TestState SnapshotForTest()
        {
            lock (_lock)
            {
                var g = new Dictionary<string, GlobalDiscordLink>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, GlobalDiscordLink> kv in _global) g[kv.Key] = kv.Value.Copy();
                return new TestState
                {
                    Links  = new Dictionary<string, string>(_links, StringComparer.OrdinalIgnoreCase),
                    Ids    = new Dictionary<string, ulong>(_ids, StringComparer.OrdinalIgnoreCase),
                    Global = g,
                };
            }
        }

        // Memory and file both, so a suite's own links never outlive it on disk.
        internal static void RestoreForTest(TestState s)
        {
            lock (_lock)
            {
                _links.Clear();  foreach (var kv in s.Links)  _links[kv.Key]  = kv.Value;
                _ids.Clear();    foreach (var kv in s.Ids)    _ids[kv.Key]    = kv.Value;
                _global.Clear(); foreach (var kv in s.Global) _global[kv.Key] = kv.Value.Copy();
                _v1Text = null;
            }
            SaveToDisk();
        }

        internal static void SeedDuplicateForTest(string a, string b, ulong id)
        {
            lock (_lock) { _links[a] = "dup"; _links[b] = "dup"; _ids[a] = id; _ids[b] = id; }
        }

        // Pre-snowflake files carry only Links, so DiscordIds can arrive empty and those entries stay name-only.
        // A v1 file has no SchemaVersion and no GlobalLinks; both read as their v1 meaning.
        private class PersistedState
        {
            public int SchemaVersion { get; set; } = 1;
            public Dictionary<string, string> Links      { get; set; } = new Dictionary<string, string>();
            public Dictionary<string, ulong>  DiscordIds { get; set; } = new Dictionary<string, ulong>();
            public Dictionary<string, GlobalDiscordLink> GlobalLinks { get; set; } = new Dictionary<string, GlobalDiscordLink>();
        }
    }
}
