using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using KMHServerAddon.Diagnostics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Persistence
{
    // Read-only and checksummed; the format is documented in SNAPSHOTS.txt.
    internal static class KmhSnapshot
    {
        // A key may be added, but never repurposed: old snapshots are read by humans adjudicating disputes.
        public const int SchemaVersion = 2;

        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Include,
        };

        public static string Season() => "S" + Features.Seasons.SeasonStore.CurrentSeason;

        // Seconds, not minutes, or two snapshots in one minute share a folder and the later overwrites the earlier.
        public const string LeafFormat       = "yyyy-MM-dd_HH-mm-ss";
        private const string LegacyLeafFormat = "yyyy-MM-dd_HH-mm";

        public static string FolderName(string matchTimestamp)
            => string.IsNullOrWhiteSpace(matchTimestamp)
                ? DateTime.UtcNow.ToString(LeafFormat)
                : SanitizePart(matchTimestamp.Trim());

        // A match timestamp is an identity the caller chose, so only the auto-named path is made unique.
        internal static string ReserveLeaf(string parent, string baseName, bool named)
        {
            Directory.CreateDirectory(parent);
            string candidate = Path.Combine(parent, baseName);
            if (named || !Directory.Exists(candidate)) return candidate;
            for (int i = 2; i < 1000; i++)
            {
                string next = Path.Combine(parent, $"{baseName}-{i}");
                if (!Directory.Exists(next)) return next;
            }
            return Path.Combine(parent, $"{baseName}-{Guid.NewGuid().ToString("N").Substring(0, 6)}");
        }

        public static bool SnapshotServer(string matchTimestamp, string sourceSaveTimestamp, out string dir, out string error)
        {
            dir = null; error = null;
            List<string> warnings = new List<string>();
            try
            {
                string folder = FolderName(matchTimestamp);
                dir = ReserveLeaf(Path.Combine(KmhDataPaths.SnapshotsRoot, Season(), "_server"),
                                  folder, !string.IsNullOrWhiteSpace(matchTimestamp));

                // Read under the gate, or a trade landing between reads snapshots a state that never existed.
                var raw = new List<(string Label, string Json)>();
                // Snapshots are handed to moderators.
                try { Maintenance.KmhRedact.RegisterSecret(Features.Discord.DiscordConfig.LoadOrDefault()?.BotToken); } catch { }
                Maintenance.KmhMaintenanceGate.Run(Maintenance.KmhMaintenanceReason.Backup, () =>
                {
                    // A move admitted before the gate closed would be half in the read, as a backup waits for it too.
                    if (!Maintenance.KmhValueOps.WaitForIdle(KmhDataBackup.QuiesceWait))
                        warnings.Add("a value move was still running when this was read - it may hold half of it");
                    Maintenance.KmhDataFlush.FlushAll();
                    foreach (KmhDataPaths.DataFile f in KmhDataPaths.KnownDataFiles)
                    {
                        try
                        {
                            if (!IncludedInServerSnapshot(f.Label)) continue;
                            // The treasury spans many files; its entry is the whole store in its old single-file shape.
                            if (string.Equals(f.Path, KmhDataPaths.TreasuryMetaFile, StringComparison.OrdinalIgnoreCase))
                            { raw.Add((f.Label, Features.Treasury.TreasuryStore.LegacyJson())); continue; }
                            if (!File.Exists(f.Path)) continue;
                            string text = File.ReadAllText(f.Path);
                            raw.Add((f.Label, RedactedInServerSnapshot(f.Label) ? Maintenance.KmhRedact.Json(text) : text));
                        }
                        catch (Exception ex) { warnings.Add($"store '{f.Label}' skipped: {ex.Message}"); }
                    }
                });

                JObject stores = new JObject();
                List<string> included = new List<string>();
                foreach ((string Label, string Json) s in raw)
                {
                    try { stores[s.Label] = JToken.Parse(s.Json); included.Add(s.Label); }
                    catch (Exception ex) { warnings.Add($"store '{s.Label}' skipped: {ex.Message}"); }
                }

                JObject snap = new JObject
                {
                    ["schema_version"]         = SchemaVersion,
                    ["kmh_build"]              = SubProtocol.KmhProtocol.BuildVersion,
                    ["season"]                 = Season(),
                    ["kind"]                   = "server",
                    ["server_name"]            = KmhServerIdentity.Name,
                    ["server_id"]              = KmhServerIdentity.Id,
                    ["generated_utc"]          = DateTime.UtcNow.ToString("o"),
                    ["match_timestamp"]        = folder,
                    ["source_save_timestamp"]  = sourceSaveTimestamp ?? "",
                    ["stores"]                 = stores,
                };

                WriteWithManifest(dir, "kmh_server_snapshot.json", "kmh_server_manifest.json", snap, "server",
                    playerId: null, matchTs: folder, sourceSaveTs: sourceSaveTimestamp, includedStores: included,
                    sharedStateInvolved: true, requiresAdminReview: true, warnings: warnings);
                RaiseCreated("server", "", folder, dir);
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        // Identity holds the server's keys; configs hold the bot token, so they go in masked.
        internal static bool IncludedInServerSnapshot(string label) => !(label ?? "").StartsWith("Identity/", StringComparison.Ordinal);
        internal static bool RedactedInServerSnapshot(string label) => (label ?? "").StartsWith("Config/", StringComparison.Ordinal);

        // One list, so the writer and its coverage test can never disagree about what a player record contains.
        private static void GatherPlayer(string user, JObject data, List<string> included, List<string> warnings)
        {
            Gather(data, included, warnings, "standings", () =>
                Features.PlayerStats.PlayerStatsStore.BuildSnapshot().Entries.FirstOrDefault(e => Eq(e.Username, user)));
            Gather(data, included, warnings, "colonist", () => Features.PlayerStats.PlayerStatsStore.GetColonist(user));
            Gather(data, included, warnings, "roster", () =>
                Features.PlayerStats.PlayerStatsStore.BuildColonistRoster().Colonists.Where(c => Eq(c.Owner, user)).ToList());
            Gather(data, included, warnings, "reputation", () =>
                Features.Reputation.ReputationStore.BuildSnapshot().Entries.FirstOrDefault(r => Eq(r.Username, user)));
            Gather(data, included, warnings, "treasury", () => Features.Treasury.TreasuryStore.GetSnapshotFor(user));
            Gather(data, included, warnings, "guild", () => Features.Guilds.GuildStore.BuildEnvelopeFor(user));
            Gather(data, included, warnings, "guild_invites", () => Features.Guilds.GuildStore.InvitesFor(user));
            Gather(data, included, warnings, "marketplace_listings", () =>
                Features.Marketplace.MarketplaceStore.BuildSnapshot(user).Listings.Where(l => Eq(l.SellerUsername, user)).ToList());
            Gather(data, included, warnings, "auctions", () =>
                Features.Auctions.AuctionStore.AllForAdmin().Where(a => Eq(a.SellerUsername, user) || Eq(a.HighBidder, user)).ToList());
            Gather(data, included, warnings, "wants", () =>
                Features.WantBoard.WantStore.AllForAdmin().Where(w => Eq(w.BuyerUsername, user)).ToList());
            Gather(data, included, warnings, "quests", () =>
                Features.Quests.QuestStore.BuildSnapshot(user).Quests.Where(q => Eq(q.PosterUsername, user) || Eq(q.ClaimedByUsername, user)).ToList());
            Gather(data, included, warnings, "sites", () =>
                Features.Sites.SiteStore.AllForApi().Where(s => Eq(s.OwnerUsername, user) || (s.Workers != null && s.Workers.Any(w => Features.Sites.SiteWorkerKey.IsOwnedBy(w, user)))).ToList());
            Gather(data, included, warnings, "roadworks", () => Features.Roadworks.RoadworksStore.ProjectsFor(user));
            // "notifications" is the offline notice queue, "player_mail" the Mail feature - never merge the keys.
            Gather(data, included, warnings, "notifications", () => Features.Notifications.NotificationStore.PeekForUser(user));
            Gather(data, included, warnings, "player_mail", () => Features.Mail.MailStore.BuildView(user));
            Gather(data, included, warnings, "recovery", () => Features.Recovery.RecoveryStore.ForUser(user));
            Gather(data, included, warnings, "blocks", () => Features.Chat.ChatModerationStore.BlockedSetFor(user));
            Gather(data, included, warnings, "linked_account", () =>
                Features.LinkedAccounts.LinkedAccountsStore.TryGetLink(user, out string dn)
                    ? new { linked = true, discord_name = dn, discord_id = Features.LinkedAccounts.LinkedAccountsStore.DiscordIdFor(user).ToString() }
                    : (object)new { linked = false });
            Gather(data, included, warnings, "guild_contributions", () =>
            {
                string g = Features.Guilds.GuildStore.CurrentGuildOf(user);
                return string.IsNullOrEmpty(g)
                    ? new List<Features.Guilds.Contributions.KmhGuildContribution>()
                    : Features.Guilds.Contributions.KmhGuildContributionLedger.ForPlayer(g, user);
            });
            Gather(data, included, warnings, "ledger", () => LedgerFor(user));
        }

        // Set for one 'snapshot all': the ledger read once rather than once per player.
        private static Dictionary<string, List<string>> _ledgerByUser;

        private static List<string> LedgerFor(string user)
        {
            Dictionary<string, List<string>> all = _ledgerByUser;
            if (all == null) return TransactionLedger.ReadRecent(LedgerLines, user);
            return all.TryGetValue(user ?? "", out List<string> l) ? l : new List<string>();
        }

        internal const int LedgerLines = 200;

        // Coverage seam. Callers pass a username that cannot exist, so no store is created by asking.
        public static List<string> PlayerStoreKeys(string username)
        {
            List<string> included = new List<string>();
            GatherPlayer(username ?? "", new JObject(), included, new List<string>());
            return included;
        }

        public static bool SnapshotPlayer(string username, string matchTimestamp, string sourceSaveTimestamp, out string dir, out string error)
        {
            dir = null; error = null;
            if (string.IsNullOrWhiteSpace(username)) { error = "no username"; return false; }
            List<string> warnings = new List<string>();
            List<string> included = new List<string>();
            try
            {
                string user = username.Trim();
                JObject data = new JObject();
                bool inGuild = false;
                // The guild comes from a different store again, so both are read while value moves are held.
                Maintenance.KmhMaintenanceGate.Run(Maintenance.KmhMaintenanceReason.Backup, () =>
                {
                    if (!Maintenance.KmhValueOps.WaitForIdle(KmhDataBackup.QuiesceWait))
                        warnings.Add("a value move was still running when this was read - it may hold half of it");
                    GatherPlayer(user, data, included, warnings);
                    try { inGuild = !string.IsNullOrEmpty(Features.Guilds.GuildStore.CurrentGuildOf(user)); } catch { }
                });

                // Legacy/partial item state can't be proven on restore -> require admin review.
                bool unprovenItems = false;
                try
                {
                    foreach (JProperty it in (data["treasury"]?["items"] as JObject)?.Properties() ?? System.Linq.Enumerable.Empty<JProperty>())
                    {
                        Util.ItemKey.Split(it.Name, out string idef, out _, out _);
                        if (!Items.KmhItemSafety.IsSimpleGeneratedResource(idef)) { unprovenItems = true; break; }
                    }
                    if (!unprovenItems)
                        foreach (JToken pt in (data["treasury"]?["item_payloads"] as JArray) ?? new JArray())
                        {
                            string fid = (string)pt["fidelity"] ?? "";
                            if (((bool?)pt["legacy"] ?? false) || fid != Items.KmhThingPayload.FidelityFull) { unprovenItems = true; break; }
                        }
                }
                catch { }
                if (unprovenItems) warnings.Add("snapshot contains legacy/partial item(s) whose exact state can't be proven on restore");
                int pendingDeposits = 0;
                try { pendingDeposits = (data["treasury"]?["pending_deposits"] as JArray)?.Count ?? 0; } catch { }
                if (pendingDeposits > 0) warnings.Add($"snapshot contains {pendingDeposits} pending (unconfirmed) deposit(s) - not spendable; reconcile against the client save, don't mint");
                bool review = inGuild || unprovenItems || pendingDeposits > 0;

                string leaf = SanitizePart(user);
                if (string.Equals(leaf, "_server", StringComparison.OrdinalIgnoreCase)) leaf += "_p";   // don't collide with the reserved server folder
                string folder = FolderName(matchTimestamp);
                dir = ReserveLeaf(Path.Combine(KmhDataPaths.SnapshotsRoot, Season(), leaf),
                                  folder, !string.IsNullOrWhiteSpace(matchTimestamp));

                JObject snap = new JObject
                {
                    ["schema_version"]        = SchemaVersion,
                    ["kmh_build"]             = SubProtocol.KmhProtocol.BuildVersion,
                    ["season"]                = Season(),
                    ["kind"]                  = "player",
                    ["player_id"]             = user,
                    ["server_name"]           = KmhServerIdentity.Name,
                    ["server_id"]             = KmhServerIdentity.Id,
                    ["generated_utc"]         = DateTime.UtcNow.ToString("o"),
                    ["match_timestamp"]       = folder,
                    ["source_save_timestamp"] = sourceSaveTimestamp ?? "",
                    ["in_guild"]              = inGuild,
                    ["data"]                  = data,
                };

                WriteWithManifest(dir, "kmh_player_snapshot.json", "kmh_player_manifest.json", snap, "player",
                    playerId: user, matchTs: folder, sourceSaveTs: sourceSaveTimestamp, includedStores: included,
                    sharedStateInvolved: inGuild, requiresAdminReview: review, warnings: warnings);
                RaiseCreated("player", user, folder, dir);
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        public static int SnapshotAll(string matchTimestamp, out string serverDir, List<string> failures)
        {
            int written = 0;
            if (SnapshotServer(matchTimestamp, null, out serverDir, out string sErr)) written++;
            else failures?.Add($"server: {sErr}");

            List<string> users = new List<string>();
            try { foreach (var e in Features.PlayerStats.PlayerStatsStore.BuildSnapshot().Entries) if (!string.IsNullOrEmpty(e.Username)) users.Add(e.Username); }
            catch (Exception ex) { failures?.Add($"enumerate players: {ex.Message}"); }

            // Lines written while this runs are in the next snapshot, not this one's ledger list.
            try { _ledgerByUser = TransactionLedger.ReadRecentByUser(LedgerLines); }
            catch (Exception ex) { failures?.Add($"ledger: {ex.Message}"); }
            try
            {
                foreach (string u in users)
                {
                    if (SnapshotPlayer(u, matchTimestamp, null, out _, out string pErr)) written++;
                    else failures?.Add($"{u}: {pErr}");
                }
            }
            finally { _ledgerByUser = null; }
            return written;
        }

        // Typed by an admin: a UNC path would have the host authenticate to another machine, so only folders under Snapshots resolve.
        internal static string ResolveSnapshotDir(string arg)
        {
            string s = (arg ?? "").Trim();
            if (s.Length == 0 || s.StartsWith(@"\\", StringComparison.Ordinal) || s.StartsWith("//", StringComparison.Ordinal)) return null;
            string root = Path.GetFullPath(KmhDataPaths.SnapshotsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string full;
            try { full = Path.GetFullPath(Path.IsPathRooted(s) ? s : Path.Combine(root, s)); }
            catch (Exception) { return null; }
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return full.StartsWith(root + Path.DirectorySeparatorChar, cmp) ? full : null;
        }

        public static bool Verify(string dirArg, out string detail)
        {
            detail = null;
            try
            {
                string dir = ResolveSnapshotDir(dirArg);
                if (dir == null) { detail = "only a folder under KMH-Data/Snapshots can be checked"; return false; }
                if (!Directory.Exists(dir)) { detail = "folder not found"; return false; }
                string manifestPath = Directory.GetFiles(dir, "*_manifest.json").FirstOrDefault();
                if (manifestPath == null) { detail = "no manifest"; return false; }
                JObject manifest = JObject.Parse(File.ReadAllText(manifestPath));
                JArray files = manifest["files"] as JArray;
                if (files == null) { detail = "manifest has no files list"; return false; }
                foreach (JToken f in files)
                {
                    string name = (string)f["name"];
                    string want = (string)f["sha256"];
                    if (string.IsNullOrEmpty(name) || Path.GetFileName(name) != name) { detail = "the manifest names a file outside the snapshot"; return false; }
                    string p = Path.Combine(dir, name);
                    if (!File.Exists(p)) { detail = $"missing {name}"; return false; }
                    string got = Sha256Hex(File.ReadAllText(p));
                    if (!string.Equals(got, want, StringComparison.OrdinalIgnoreCase)) { detail = $"checksum mismatch on {name}"; return false; }
                    JToken.Parse(File.ReadAllText(p));
                }
                detail = $"ok ({files.Count} file(s), schema v{(int?)manifest["schema_version"] ?? 0})";
                return true;
            }
            catch (Exception ex) { detail = ex.Message; return false; }
        }

        private static DateTime _lastPrune = DateTime.MinValue;

        public static void PruneOldIfDue()
        {
            if ((DateTime.UtcNow - _lastPrune).TotalMinutes < 15) return;
            _lastPrune = DateTime.UtcNow;

            int days = Maintenance.MaintenanceConfig.Current.SnapshotRetentionDays;
            int maxPer = Maintenance.MaintenanceConfig.Current.SnapshotMaxPerPlayer;
            if (days <= 0 && maxPer <= 0) return;

            try
            {
                if (!Directory.Exists(KmhDataPaths.SnapshotsRoot)) return;
                DateTime cutoff = DateTime.UtcNow.AddDays(-days);
                int pruned = 0;

                foreach (string seasonDir in Directory.GetDirectories(KmhDataPaths.SnapshotsRoot))
                foreach (string leafDir in Directory.GetDirectories(seasonDir))   // <PlayerId> or _server
                {
                    List<(string path, DateTime when)> stamps = new List<(string, DateTime)>();
                    foreach (string ts in Directory.GetDirectories(leafDir))
                        stamps.Add((ts, LeafTime(ts)));
                    stamps.Sort((a, b) => b.when.CompareTo(a.when));

                    for (int i = 0; i < stamps.Count; i++)
                    {
                        bool tooOld  = days > 0 && stamps[i].when < cutoff;
                        bool overCap = maxPer > 0 && i >= maxPer;
                        if (tooOld || overCap) { try { Directory.Delete(stamps[i].path, true); pruned++; } catch { } }
                    }
                }
                if (pruned > 0) ServerLog.Info($"Pruned {pruned} old snapshot folder(s).");
            }
            catch (Exception ex) { ServerLog.Warn($"Snapshot prune skipped: {ex.Message}"); }
        }

        // Retention sorts on this, and a prefix read keeps a uniqueness suffix from dropping it back to mtime.
        private static DateTime LeafTime(string dir)
        {
            string name = Path.GetFileName(dir) ?? "";
            const System.Globalization.DateTimeStyles Utc =
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal;
            foreach (string fmt in new[] { LeafFormat, LegacyLeafFormat })
            {
                if (name.Length >= fmt.Length
                    && DateTime.TryParseExact(name.Substring(0, fmt.Length), fmt,
                        System.Globalization.CultureInfo.InvariantCulture, Utc, out DateTime t))
                    return t;
            }
            try { return Directory.GetLastWriteTimeUtc(dir); } catch { return DateTime.UtcNow; }
        }

        // One request per line: "player <user> [ts]" | "server [ts]" | "all [ts]" (# = comment). Deleted after use.
        public static void ConsumePendingRequests()
        {
            string marker = KmhDataPaths.SnapshotRequestFile;
            string[] lines;
            try { if (!File.Exists(marker)) return; lines = File.ReadAllLines(marker); }
            catch (Exception ex) { ServerLog.Warn($"Snapshot request unreadable: {ex.Message}"); return; }
            try { File.Delete(marker); } catch { }

            int done = 0;
            foreach (string raw in lines)
            {
                string line = (raw ?? "").Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                string[] p = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                string kind = p[0].ToLowerInvariant();
                try
                {
                    if (kind == "player" && p.Length >= 2) { SnapshotPlayer(p[1], p.Length > 2 ? p[2] : null, null, out _, out _); done++; }
                    else if (kind == "server")             { SnapshotServer(p.Length > 1 ? p[1] : null, null, out _, out _); done++; }
                    else if (kind == "all")                { SnapshotAll(p.Length > 1 ? p[1] : null, out _, null); done++; }
                    else ServerLog.Warn($"Snapshot request: unknown line '{line}'");
                }
                catch (Exception ex) { ServerLog.Warn($"Snapshot request '{line}' failed: {ex.Message}"); }
            }
            if (done > 0) ServerLog.Info($"Snapshot requests consumed ({done}).");
        }

        public static void PreviewPlayer(string dirArg, Action<string> reply)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dirArg)) { reply("Usage: kmh restore-preview-player <snapshot-folder>"); return; }
                string dir = ResolveSnapshotDir(dirArg);
                if (dir == null) { reply("Only a folder under KMH-Data/Snapshots can be previewed."); return; }
                string snapPath = Path.Combine(dir, "kmh_player_snapshot.json");
                if (!File.Exists(snapPath)) { reply($"No kmh_player_snapshot.json in {dir}"); return; }

                JObject snap = JObject.Parse(File.ReadAllText(snapPath));
                string user = (string)snap["player_id"] ?? "";
                if (string.IsNullOrEmpty(user)) { reply("Snapshot has no player_id."); return; }
                JObject data = snap["data"] as JObject ?? new JObject();

                reply($"=== restore-preview (player '{user}', snapshot {(string)snap["match_timestamp"]}) ===");

                long snapSilver = (long?)(data["treasury"]?["silver_balance"]) ?? 0;
                long curSilver  = 0;
                try { curSilver = Features.Treasury.TreasuryStore.GetSnapshotFor(user).SilverBalance; } catch { }
                long delta = snapSilver - curSilver;
                if (delta == 0)      reply($"  [safe] personal treasury unchanged ({curSilver}s).");
                else if (delta < 0)  reply($"  [safe/personal] treasury would DROP {Util.SilverFmt.Format(-delta)} ({curSilver} -> {snapSilver}s) - a rollback, no mint.");
                else                 reply($"  [REVIEW] treasury would RISE {Util.SilverFmt.Format(delta)} ({curSilver} -> {snapSilver}s) - jump-forward could MINT silver; needs approval.");

                long snapWealth = (long?)(data["standings"]?["wealth"]) ?? 0;
                reply($"  [safe] standings/wealth in snapshot: {Util.SilverFmt.Format(snapWealth)} (rebuilds from colony reports).");

                bool inGuild = (bool?)snap["in_guild"] ?? false;
                if (inGuild)
                    reply("  [SHARED] player is in a guild - guild vault / contributions are shared; restore needs guild/admin approval.");

                int listings = (data["marketplace_listings"] as JArray)?.Count ?? 0;
                int auctions = (data["auctions"] as JArray)?.Count ?? 0;
                int wants    = (data["wants"] as JArray)?.Count ?? 0;
                if (listings + auctions + wants > 0)
                    reply($"  [REVIEW] open escrows in snapshot (listings {listings}, auctions {auctions}, wants {wants}) - restoring may conflict with market state that moved on.");

                int legacyItems = 0, partialItems = 0, fullItems = 0;
                foreach (JProperty it in (data["treasury"]?["items"] as JObject)?.Properties() ?? System.Linq.Enumerable.Empty<JProperty>())
                {
                    Util.ItemKey.Split(it.Name, out string idef, out _, out _);
                    if (!Items.KmhItemSafety.IsSimpleGeneratedResource(idef)) legacyItems++;
                }
                foreach (JToken pt in (data["treasury"]?["item_payloads"] as JArray) ?? new JArray())
                {
                    string fid = (string)pt["fidelity"] ?? "";
                    bool leg   = (bool?)pt["legacy"] ?? false;
                    if (leg || fid == KMHServerAddon.Items.KmhThingPayload.FidelityLegacy) legacyItems++;
                    else if (fid == KMHServerAddon.Items.KmhThingPayload.FidelityMetadata) partialItems++;
                    else fullItems++;
                }
                if (fullItems > 0)
                    reply($"  [safe] {fullItems} full-state item stack(s) - exact restore.");
                if (partialItems > 0)
                    reply($"  [REVIEW] {partialItems} PARTIAL item stack(s) - deep comp/modded state unknown; restore preserves material/quality/HP/taint only.");
                if (legacyItems > 0)
                    reply($"  [REVIEW] {legacyItems} LEGACY item stack(s) (pre-payload) - taint/damage/comp state cannot be proven; must NOT be silently restored as clean/full-value.");

                // Restoring an uncommitted deposit beside a rolled-back colony re-opens the dupe window.
                int pendingDeps = (data["treasury"]?["pending_deposits"] as JArray)?.Count ?? 0;
                if (pendingDeps > 0)
                    reply($"  [REVIEW] {pendingDeps} PENDING (unconfirmed) deposit(s) in snapshot - not spendable; must be re-reconciled against the client's saved ledger, not minted on restore.");

                bool needsReview = inGuild || (listings + auctions + wants) > 0 || legacyItems > 0 || partialItems > 0 || pendingDeps > 0;
                reply(needsReview
                    ? "  requires_admin_review = TRUE (guild/escrow/legacy/partial/pending item state involved)."
                    : "  requires_admin_review = false (personal, fully-proven state).");
                reply("Preview only - nothing changed. One player cannot be restored alone; 'kmh restore' brings back a whole backup.");
            }
            catch (Exception ex) { reply($"Preview failed: {ex.Message}"); }
        }

        private static void RaiseCreated(string kind, string playerId, string matchTs, string dir)
        {
            try
            {
                Extensibility.KmhEventBus.Instance.RaiseSnapshotCreated(new KMH.Sdk.Server.Events.SnapshotCreatedEvent
                { Kind = kind, PlayerId = playerId, Season = Season(), MatchTimestamp = matchTs, Dir = dir });
            }
            catch { }
        }

        private static void Gather(JObject into, List<string> included, List<string> warnings, string key, Func<object> get)
        {
            try
            {
                object v = get();
                into[key] = v == null ? JValue.CreateNull() : JToken.FromObject(v, JsonSerializer.Create(JsonSettings));
                included.Add(key);
            }
            catch (Exception ex) { warnings.Add($"{key} skipped: {ex.Message}"); into[key] = JValue.CreateNull(); }
        }

        private static void WriteWithManifest(string dir, string snapName, string manifestName, JObject snap, string kind,
            string playerId, string matchTs, string sourceSaveTs, List<string> includedStores,
            bool sharedStateInvolved, bool requiresAdminReview, List<string> warnings)
        {
            Directory.CreateDirectory(dir);

            string snapJson = JsonConvert.SerializeObject(snap, JsonSettings);
            WriteAtomic(Path.Combine(dir, snapName), snapJson);

            JObject manifest = new JObject
            {
                ["schema_version"]        = SchemaVersion,
                ["kmh_build"]             = SubProtocol.KmhProtocol.BuildVersion,
                ["season"]                = Season(),
                ["kind"]                  = kind,
                ["player_id"]             = playerId ?? "",
                ["server_name"]           = KmhServerIdentity.Name,
                ["server_id"]             = KmhServerIdentity.Id,
                ["generated_utc"]         = DateTime.UtcNow.ToString("o"),
                ["match_timestamp"]       = matchTs,
                ["source_save_timestamp"] = sourceSaveTs ?? "",
                ["included_stores"]       = new JArray(includedStores),
                ["shared_state_involved"] = sharedStateInvolved,
                ["requires_admin_review"] = requiresAdminReview,
                ["files"]                 = new JArray(new JObject
                {
                    ["name"]   = snapName,
                    ["sha256"] = Sha256Hex(snapJson),
                    ["bytes"]  = Encoding.UTF8.GetByteCount(snapJson),
                }),
                ["warnings"]              = new JArray(warnings ?? new List<string>()),
                ["errors"]                = new JArray(),
            };
            WriteAtomic(Path.Combine(dir, manifestName), JsonConvert.SerializeObject(manifest, JsonSettings));
        }

        private static void WriteAtomic(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";   // unique so concurrent writers don't clash
            try { File.WriteAllText(tmp, content); File.Move(tmp, path, overwrite: true); }
            catch { try { File.Delete(tmp); } catch { } throw; }
        }

        private static string Sha256Hex(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s ?? "")));

        private static string SanitizePart(string s)
        {
            if (string.IsNullOrEmpty(s)) return "_";
            StringBuilder sb = new StringBuilder(s.Length);
            foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' ? c : '_');
            string r = sb.ToString().Trim('.', ' ');
            return r.Length == 0 ? "_" : r;
        }

        private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
