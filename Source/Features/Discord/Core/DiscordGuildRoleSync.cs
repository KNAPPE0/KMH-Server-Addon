using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Discord.Rest;
using Discord.WebSocket;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Extensibility;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Features.Discord
{
    internal static class DiscordGuildRoleSync
    {
        private static bool _started;
        private static readonly object _lock = new object();
        private static Dictionary<string, string> _applied
            = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // The Discord account each player's roles were last given to, so a relink strips the old account first.
        private static Dictionary<string, ulong> _accountOf = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        private static HashSet<ulong> _created = new HashSet<ulong>();
        // The guild incarnation each role was made for, so a guild re-created under the name never inherits it.
        private static Dictionary<ulong, (string Guild, string Incarnation)> _madeFor = new Dictionary<ulong, (string, string)>();
        private static readonly Dictionary<string, DateTime> _retryAfter = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        internal static readonly TimeSpan MissingMemberRetry = TimeSpan.FromMinutes(10);

        // Derived from the rank constants so no rank's role is missed when roles are taken back.
        private static readonly Regex KmhRolePattern = new Regex(@"^.+ \((" + string.Join("|",
            typeof(Guilds.Dto.GuildMemberDto).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name.StartsWith("Rank", StringComparison.Ordinal))
                .Select(f => Regex.Escape(RankLabel((string)f.GetRawConstantValue())))) + @")\)$", RegexOptions.Compiled);

        internal enum RoleChoice { UseOurs, Create, Refuse }

        // A guild named after an owner's own role must not be handed that role: only roles this server made are used.
        internal static RoleChoice Choose(IEnumerable<(ulong Id, string Name)> roles, string target, ICollection<ulong> created, out ulong id,
                                          ICollection<ulong> retired = null)
        {
            id = 0;
            bool taken = false;
            foreach ((ulong Id, string Name) r in roles)
            {
                if (!string.Equals(r.Name, target, StringComparison.Ordinal)) continue;
                if (retired != null && retired.Contains(r.Id)) continue;
                if (created.Contains(r.Id)) { id = r.Id; return RoleChoice.UseOurs; }
                taken = true;
            }
            return taken ? RoleChoice.Refuse : RoleChoice.Create;
        }

        // Only roles this server made are taken away; a retired one goes even under its old name.
        internal static bool MayRemove(ulong roleId, string name, string target, ICollection<ulong> created, ICollection<ulong> retired = null)
            => created.Contains(roleId) && KmhRolePattern.IsMatch(name) && (name != target || (retired != null && retired.Contains(roleId)));

        // Made for a guild incarnation that is no longer the one holding its name.
        internal static HashSet<ulong> Retired(IDictionary<ulong, (string Guild, string Incarnation)> madeFor, Func<string, string> liveIncarnation)
        {
            var retired = new HashSet<ulong>();
            foreach (KeyValuePair<ulong, (string Guild, string Incarnation)> kv in madeFor)
                if (!string.IsNullOrEmpty(kv.Value.Incarnation) && liveIncarnation(kv.Value.Guild) != kv.Value.Incarnation) retired.Add(kv.Key);
            return retired;
        }

        private static int _reconcilePending;

        public static void Start()
        {
            if (_started) return;
            _started = true;
            LoadCache();
            KmhEventBus bus = KmhEventBus.Instance;
            bus.PlayerLinked   += e => Fire(() => OneAtATime(() => ReconcileUser(e.Username, e.DiscordId)));
            bus.PlayerUnlinked += e => Fire(() => OneAtATime(() => ReconcileUser(e.Username, e.DiscordId)));
            bus.GuildChanged   += e => { if (ChangesRoles(e?.Reason)) ScheduleReconcileAll(); };
            ServerLog.Diag("Discord: guild-role sync subscribed (Roles.SyncGuildRoles gates actual changes)");
        }

        // Catches up whatever changed while the bot was offline.
        public static void OnBridgeReady() => ScheduleReconcileAll();

        private static bool Enabled()
        {
            DiscordConfig cfg = DiscordBridge.Config;
            return cfg != null && cfg.IsEnabled && cfg.SyncGuildRolesOn && DiscordBridge.Client != null;
        }

        private static void Fire(Func<Task> work)
        {
            if (!Enabled()) return;
            _ = Task.Run(async () =>
            {
                try { await work().ConfigureAwait(false); }
                catch (Exception ex) { ServerLog.Verbose($"Discord role sync: {ex.Message}"); }
            });
        }

        // Every vault deposit raises a guild change, and none of those moves a member or a rank.
        internal static bool ChangesRoles(string reason)
            => reason != "treasury" && reason != "motd" && reason != "perk" && reason != "hall_set" && reason != "hall_removed";

        private static int _reconcileDirty;

        // One run at a time; a change mid-run marks it dirty and the run goes round again.
        private static void ScheduleReconcileAll()
        {
            if (!Enabled()) return;
            Interlocked.Exchange(ref _reconcileDirty, 1);
            if (Interlocked.CompareExchange(ref _reconcilePending, 1, 0) != 0) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (Interlocked.Exchange(ref _reconcileDirty, 0) == 1)
                    {
                        await Task.Delay(2500).ConfigureAwait(false);
                        try { await OneAtATime(ReconcileAll).ConfigureAwait(false); }
                        catch (Exception ex) { ServerLog.Verbose($"Discord role reconcile-all: {ex.Message}"); }
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _reconcilePending, 0);
                    if (Volatile.Read(ref _reconcileDirty) == 1) ScheduleReconcileAll();
                }
            });
        }


        private static readonly SemaphoreSlim _one = new SemaphoreSlim(1, 1);

        // One reconcile at a time: two at once could both create the same guild's role.
        private static async Task OneAtATime(Func<Task> work)
        {
            await _one.WaitAsync().ConfigureAwait(false);
            try { await work().ConfigureAwait(false); }
            finally { _one.Release(); }
        }

        private static async Task ReconcileAll()
        {
            if (!Enabled()) return;
            try
            {
                foreach (KeyValuePair<string, ulong> kv in Candidates())
                    await ReconcileUser(kv.Key, kv.Value, save: false).ConfigureAwait(false);
                await DeleteRetiredRoles().ConfigureAwait(false);
            }
            finally { SaveCache(); }
        }

        // After a full pass every member is off a retired role, so the role itself goes; Discord caps a server at 250.
        private static async Task DeleteRetiredRoles()
        {
            SocketGuild sg = DiscordBridge.Client?.GetGuild(DiscordBridge.Config.AllowedGuildIds.FirstOrDefault());
            if (sg == null) return;
            List<ulong> retired;
            lock (_lock) retired = Retired(_madeFor, Guilds.GuildStore.IncarnationOf).Where(_created.Contains).ToList();
            foreach (ulong id in retired)
            {
                try { if (sg.GetRole(id) is SocketRole r) await r.DeleteAsync().ConfigureAwait(false); }
                catch (Exception ex) { ServerLog.WarnOnce("discord-role-delete:" + id, $"Discord role sync: can't delete a retired guild role ({ex.Message})"); continue; }
                lock (_lock) { _created.Remove(id); _madeFor.Remove(id); }
            }
        }

        // The account to strip before this one is served: the one that held the roles, when the player has relinked.
        internal static ulong PreviousAccount(ulong held, ulong discordId, bool isCurrentLink)
            => isCurrentLink && held != 0 && held != discordId ? held : 0;

        // Every Discord account a player could act as, current or not: a stale one is reconciled too, which strips its roles.
        internal static List<KeyValuePair<string, ulong>> Candidates()
        {
            var all = new List<KeyValuePair<string, ulong>>(LinkedAccounts.LinkedAccountsStore.AllLinked());
            foreach (KeyValuePair<string, LinkedAccounts.GlobalDiscordLink> kv in LinkedAccounts.LinkedAccountsStore.AllGlobalLinks())
                if (kv.Value.IsAccepted && kv.Value.Snowflake != 0) all.Add(new KeyValuePair<string, ulong>(kv.Key, kv.Value.Snowflake));
            return all;
        }

        // A role follows the resolver's act answer, so it goes with the link however that link ended.
        internal static bool IsCurrent(string username, ulong discordId)
            => discordId != 0 && LinkedAccounts.DiscordIdentity.DiscordFor(username, LinkedAccounts.DiscordIdentity.Act) == discordId;

        private static async Task ReconcileUser(string username, ulong discordId, bool save = true)
        {
            if (!Enabled() || string.IsNullOrEmpty(username) || discordId == 0) return;

            await LinkedAccounts.DiscordIdentity.ConfirmAsync(discordId, LinkedAccounts.DiscordIdentity.Act).ConfigureAwait(false);
            bool current = IsCurrent(username, discordId);
            ulong held;
            lock (_lock) held = _accountOf.TryGetValue(username, out ulong h) ? h : 0;
            ulong previous = PreviousAccount(held, discordId, current);
            if (previous != 0) await ReconcileUser(username, previous, save: false).ConfigureAwait(false);

            // Empty target is the unlinked or guildless case, which then strips every KMH role below.
            string target = "", guild = null, incarnation = null;
            if (current)
            {
                guild = Guilds.GuildStore.CurrentGuildOf(username);
                if (!string.IsNullOrEmpty(guild))
                {
                    target = $"{guild} ({RankLabel(Guilds.GuildStore.RankOf(username))})";
                    incarnation = Guilds.GuildStore.IncarnationOf(guild) ?? "";
                }
            }
            // Includes the incarnation, so joining a re-created guild of the same name counts as a change.
            string applied = target.Length == 0 ? "" : target + "\u001f" + incarnation;

            lock (_lock)
            {
                if (_applied.TryGetValue(username, out string prev) && prev == applied && held == discordId) return;
                // A linked player not in the Discord server would cost a lookup every run, so back off.
                if (_retryAfter.TryGetValue(username, out DateTime until) && DateTime.UtcNow < until) return;
            }

            DiscordSocketClient client = DiscordBridge.Client;
            ulong guildId = DiscordBridge.Config.AllowedGuildIds.FirstOrDefault();
            if (client == null || guildId == 0) return;
            SocketGuild sg = client.GetGuild(guildId);
            if (sg == null) return;

            RestGuildUser user = await client.Rest.GetGuildUserAsync(guildId, discordId).ConfigureAwait(false);
            if (user == null)
            {
                lock (_lock) _retryAfter[username] = DateTime.UtcNow + MissingMemberRetry;
                SetApplied(username, "", discordId, current, save);
                return;
            }
            lock (_lock) _retryAfter.Remove(username);

            HashSet<ulong> created, retired;
            lock (_lock) { created = new HashSet<ulong>(_created); retired = Retired(_madeFor, Guilds.GuildStore.IncarnationOf); }
            foreach (ulong rid in user.RoleIds.ToArray())
            {
                SocketRole r = sg.GetRole(rid);
                if (r == null || !MayRemove(r.Id, r.Name, target, created, retired)) continue;
                try { await user.RemoveRoleAsync(r).ConfigureAwait(false); }
                catch (Exception ex) { ServerLog.Verbose($"role remove '{r.Name}' from {username}: {ex.Message}"); }
            }

            if (!string.IsNullOrEmpty(target))
            {
                IRole role = null;
                switch (Choose(sg.Roles.Select(r => (r.Id, r.Name)), target, created, out ulong ours, retired))
                {
                    case RoleChoice.UseOurs:
                        role = sg.GetRole(ours);
                        // A role made before incarnations were recorded belongs to the guild that holds the name now.
                        lock (_lock) if (!_madeFor.ContainsKey(ours)) _madeFor[ours] = (guild, incarnation);
                        break;
                    case RoleChoice.Refuse:
                        ServerLog.WarnOnce("discord-role:" + target, $"Discord role sync: a role named '{target}' already exists and was not made by Colony Nexus, so it is not given to guild members. Rename that role or the guild.");
                        return;
                    default:
                        try { role = await sg.CreateRoleAsync(target, GuildPermissions.None, null, false, false).ConfigureAwait(false); }
                        catch (Exception ex) { ServerLog.WarnOnce("discord-role-create:" + target, $"Discord role sync: can't create '{target}' - does the bot have Manage Roles? ({ex.Message})"); return; }
                        lock (_lock) { _created.Add(role.Id); _madeFor[role.Id] = (guild, incarnation); }
                        SaveCache();
                        break;
                }
                if (role == null) return;
                if (!user.RoleIds.Contains(role.Id))
                {
                    try { await user.AddRoleAsync(role).ConfigureAwait(false); }
                    catch (Exception ex) { ServerLog.WarnOnce("discord-role-add:" + target, $"Discord role sync: can't add '{target}' to members - is the bot's role above it? ({ex.Message})"); return; }
                }
            }

            SetApplied(username, applied, discordId, current, save);
        }

        private static string RankLabel(string rank)
        {
            if (string.IsNullOrEmpty(rank)) return "Member";
            return char.ToUpperInvariant(rank[0]) + rank.Substring(1).ToLowerInvariant();
        }

        // Empty outcomes are kept too, or every guildless player costs a lookup and a save each run.
        internal static void SetApplied(string username, string role, ulong discordId, bool isCurrentLink, bool save = true)
        {
            lock (_lock)
            {
                _applied[username] = role ?? "";
                if (isCurrentLink) _accountOf[username] = discordId;
                else if (_accountOf.TryGetValue(username, out ulong had) && had == discordId) _accountOf.Remove(username);
            }
            if (save) SaveCache();
        }

        internal static bool AppliedForTest(string username, out string role) { lock (_lock) return _applied.TryGetValue(username, out role); }

        private sealed class Made
        {
            public string Guild { get; set; } = "";
            public string Incarnation { get; set; } = "";
        }

        private sealed class Cache
        {
            public Dictionary<string, string> Applied { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public List<ulong> Created { get; set; } = new List<ulong>();
            public Dictionary<ulong, Made> MadeFor { get; set; } = new Dictionary<ulong, Made>();
            public Dictionary<string, ulong> AccountOf { get; set; } = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        }

        private static void LoadCache()
        {
            if (!JsonFileStore.TryLoad(KmhDataPaths.DiscordGuildRolesFile, out Cache c) || c == null) return;
            lock (_lock)
            {
                if (c.Applied != null) _applied = new Dictionary<string, string>(c.Applied, StringComparer.OrdinalIgnoreCase);
                if (c.Created != null) _created = new HashSet<ulong>(c.Created);
                if (c.AccountOf != null) _accountOf = new Dictionary<string, ulong>(c.AccountOf, StringComparer.OrdinalIgnoreCase);
                _madeFor = new Dictionary<ulong, (string, string)>();
                if (c.MadeFor != null)
                    foreach (KeyValuePair<ulong, Made> kv in c.MadeFor)
                        if (kv.Value != null && _created.Contains(kv.Key)) _madeFor[kv.Key] = (kv.Value.Guild ?? "", kv.Value.Incarnation ?? "");
            }
        }

        private static void SaveCache()
        {
            Cache c = new Cache();
            lock (_lock)
            {
                foreach (KeyValuePair<string, string> kv in _applied) c.Applied[kv.Key] = kv.Value;
                c.Created.AddRange(_created);
                foreach (KeyValuePair<string, ulong> kv in _accountOf) c.AccountOf[kv.Key] = kv.Value;
                foreach (KeyValuePair<ulong, (string Guild, string Incarnation)> kv in _madeFor)
                    c.MadeFor[kv.Key] = new Made { Guild = kv.Value.Guild ?? "", Incarnation = kv.Value.Incarnation ?? "" };
            }
            JsonFileStore.Save(KmhDataPaths.DiscordGuildRolesFile, c);
        }
    }
}
