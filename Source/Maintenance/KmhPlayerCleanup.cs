using System;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.Maintenance
{
    // Mutates the in-memory stores, because a hand-edited JSON file is ignored until a restart.
    internal static class KmhPlayerCleanup
    {
        // True once a confirmed wipe is written down in full.
        public static bool WipeEconomy(string user, bool commit, Action<string> reply)
        {
            if (Bad(user, "wipe-economy", reply)) return false;
            Head("wipe-economy", user, commit, reply);
            if (commit && !Backup($"wipe-economy-{user}", reply)) return false;
            if (!Open(user, commit, Features.Economy.KmhResetScope.Economy, reply)) return false;
            OwnershipWork(user, commit, reply, wholePlayer: false);
            EconomyWork(user, commit, reply);
            Close(user, commit);
            return Finish(user, commit, reply, KmhRepush.All);
        }

        public static void WipePlayer(string user, bool commit, Action<string> reply)
        {
            if (Bad(user, "wipe-player", reply)) return;
            Head("wipe-player", user, commit, reply);
            if (commit && !Backup($"wipe-player-{user}", reply)) return;
            if (!Open(user, commit, Features.Economy.KmhResetScope.Player, reply)) return;
            OwnershipWork(user, commit, reply, wholePlayer: true);
            EconomyWork(user, commit, reply);
            NonEconomyWork(user, commit, reply);
            Close(user, commit);
            Finish(user, commit, reply, KmhRepush.All);
        }

        // Intent on disk first, barrier held, generation advanced: nothing is lost and no pre-wipe op can apply.
        private static bool Open(string user, bool commit, Features.Economy.KmhResetScope scope, Action<string> reply)
        {
            if (!commit) return true;
            if (Features.Economy.KmhEconomyReset.Begin(user, "", scope, out string why)) return true;
            reply($"  [ABORT] could not record the cleanup ({why}) - no changes made.");
            return false;
        }

        private static void Close(string user, bool commit)
        {
            if (commit) Features.Economy.KmhEconomyReset.Finish(user);
        }

        public static void ResetCleanup(string user, bool commit, Action<string> reply)
        {
            if (Bad(user, "reset-cleanup", reply)) return;
            Head("reset-cleanup", user, commit, reply);
            if (commit && !Backup($"reset-cleanup-{user}", reply)) return;
            AdminCommands.KmhCleanupCommands.AuditPlayer(new[] { "audit-player", user }, reply);
            if (!Open(user, commit, Features.Economy.KmhResetScope.Economy, reply)) return;
            OwnershipWork(user, commit, reply, wholePlayer: false);
            EconomyWork(user, commit, reply);
            Close(user, commit);
            if (commit) { Features.PlayerStats.PlayerStatsStore.LoadFromDisk(); Features.PlayerStats.PlayerStatsHandler.BroadcastSnapshot(); reply("  standings rebuilt."); }
            Finish(user, commit, reply, KmhRepush.All);
        }

        public static void PurgeSites(string user, bool commit, Action<string> reply)
        {
            if (Bad(user, "purge sites owner", reply)) return;
            Head("purge sites owner", user, commit, reply);
            if (commit && !Backup($"purge-sites-{user}", reply)) return;
            (int sites, int pawns) = Features.Sites.SiteStore.PurgeOwner(user, dryRun: !commit);
            reply($"  sites owned: {sites}{(commit ? " removed" : " WOULD be removed")}; {pawns} active pawn-worker assignment(s) dropped (client pawns stay in caravan, NOT deleted).");
            if (commit) { Features.Sites.SiteHandler.BroadcastSnapshot(); ServerLog.Warn($"kmh purge sites {user}: {sites} site(s)"); }
            Tail(commit, reply);
        }

        public static void RemoveGuilds(string user, bool commit, Action<string> reply)
        {
            if (Bad(user, "remove-player-guilds", reply)) return;
            Head("remove-player-guilds", user, commit, reply);
            string g = Features.Guilds.GuildStore.CurrentGuildOf(user);
            bool owner = !string.IsNullOrEmpty(g) && Eq(Features.Guilds.GuildStore.RankOf(user), Features.Guilds.Dto.GuildMemberDto.RankOwner);
            reply($"  guild: {(string.IsNullOrEmpty(g) ? "(none)" : g)}" + (owner && !commit ? " - Owner: ownership WOULD pass to the senior member" : ""));
            if (commit && !string.IsNullOrEmpty(g))
            {
                if (!Backup($"remove-guilds-{user}", reply)) return;
                // An absent Owner hands the guild on, as a wipe does, or nobody could ever lead it again.
                if (Features.Guilds.GuildStore.LeaveForReset(user, out string heir, out string err))
                {
                    reply("  removed from guild" + (heir != null ? $"; ownership passed to {heir}" : " (guild kept unless they were its last member)") + ".");
                    TellHeir(heir, user, g);
                    try { Features.Guilds.GuildHandler.BroadcastAll(); }
                    catch (Exception ex) { ServerLog.Warn($"remove-player-guilds: guild re-push failed ({ex.Message})."); }
                }
                else reply($"  [WARN] leave failed: {err} - left intact for admin review.");
            }
            Tail(commit, reply);
        }

        private static void TellHeir(string heir, string from, string guild)
        {
            if (string.IsNullOrEmpty(heir)) return;
            Features.Notifications.KmhNotify.ToUser(heir, "positive", "You now own your guild",
                $"Staff removed {from} from '{guild}', so ownership passed to you. You are its Owner now.");
        }

        public static void Unlink(string user, bool commit, Action<string> reply)
        {
            if (Bad(user, "unlink-player", reply)) return;
            Head("unlink-player", user, commit, reply);
            if (commit)
            {
                bool saved = Features.LinkedAccounts.LinkedAccountsStore.Unlink(user);
                Features.LinkedAccounts.LinkedAccountsHandler.BroadcastSnapshot();
                reply("  Discord link removed (economy data untouched)." + (saved ? "" : Features.LinkedAccounts.LinkedAccountsStore.UnlinkNotSavedNote));
            }
            else reply("  WOULD remove the player's Discord link only.");
            Tail(commit, reply);
        }

        public static void RebuildPlayer(string user, Action<string> reply)
        {
            Features.PlayerStats.PlayerStatsStore.LoadFromDisk();
            Features.PlayerStats.PlayerStatsStore.LoadColonistsFromDisk();
            Features.PlayerStats.PlayerStatsHandler.BroadcastSnapshot();
            reply($"Rebuilt standings from disk and re-pushed (covers '{user}').");
        }

        public static void RepushAll(Action<string> reply)
        {
            KmhRepush.All();
            reply("Re-pushed every board (market, auctions, wants, quests, sites, roads, standings, reputation, world, linked accounts, season) and each connected player's guild and treasury.");
        }

        private static void EconomyWork(string user, bool commit, Action<string> reply)
        {
            (int mpL, int mpI) = Features.Marketplace.MarketplaceStore.AdminPurgeSeller(user, dryRun: !commit);
            reply($"  marketplace listings: {mpL} ({mpI} escrowed item(s){(commit ? " refunded->treasury" : "")})");

            int auc = 0;
            foreach (Features.Auctions.Dto.AuctionDto a in Features.Auctions.AuctionStore.AllForAdmin())
                if (a != null && Eq(a.SellerUsername, user)) { auc++; if (commit) Features.Auctions.AuctionStore.AdminVoid(a.Id); }
            reply($"  auctions (seller): {auc}{(commit ? " voided (bids returned to bidders)" : "")}");
            int leading = 0;
            foreach (Features.Auctions.Dto.AuctionDto a in Features.Auctions.AuctionStore.AllForAdmin())
                if (a != null && a.CurrentBid > 0 && Eq(a.HighBidder, user) && !Eq(a.SellerUsername, user)) leading++;
            if (leading > 0)
                reply($"  leading auction bids: {leading}{(commit ? " withdrawn" : " WOULD be withdrawn")} (bid silver burned; those auctions go on)");

            int want = 0;
            foreach (Features.WantBoard.Dto.WantDto w in Features.WantBoard.WantStore.AllForAdmin())
                if (w != null && Eq(w.BuyerUsername, user)) { want++; if (commit) Features.WantBoard.WantStore.AdminCancel(w.Id); }
            reply($"  want posts: {want}{(commit ? " cancelled (escrow refunded)" : "")}");

            ClearRecovery(user, commit, reply);

            // Escrow sits outside the treasury, so a wipe that skipped it could be recovered by cancelling afterwards.
            if (commit)
            {
                (int q, int m, int roads, long roadSilver) = Features.Economy.KmhEscrowPurge.BurnAll(user);
                reply($"  quest bounty escrow: {q} quest(s) removed (escrow burned)");
                reply($"  mail attachment escrow: {m} message(s) cleared (escrow burned)");
                reply($"  roadworks escrow: {roads} project(s) dropped ({Util.SilverFmt.Format(roadSilver)} reserved silver burned; completed roads kept)");
            }
            else
            {
                (int roads, long roadSilver) = Features.Roadworks.RoadworksStore.PurgeOwner(user, dryRun: true);
                reply($"  quest bounty escrow: {(Features.Economy.KmhEscrowPurge.HasQuestEscrow(user) ? "present - WOULD be removed" : "none")}");
                reply($"  mail attachment escrow: {(Features.Economy.KmhEscrowPurge.HasMailEscrow(user) ? "present - WOULD be cleared" : "none")}");
                reply($"  roadworks escrow: {(roads > 0 ? $"{roads} project(s) - WOULD drop ({Util.SilverFmt.Format(roadSilver)} reserved silver burned)" : "none")}");
            }

            // Treasury LAST: escrow above refunds into it first, so this single removal captures + logs everything.
            (long silver, int stacks, int pend) = Features.Treasury.TreasuryStore.PersonalSummary(user);
            if (commit)
            {
                long had = Features.Treasury.TreasuryStore.ResetPersonal(user);
                if (had > 0) Persistence.TransactionLedger.RecordSaved($"_personal:{user}", "admin", "wipe", -had, "", "player cleanup");
                reply($"  treasury cleared: {Util.SilverFmt.Format(Math.Max(0, had))} silver + {stacks} item stack(s) + {pend} pending removed");
            }
            else reply($"  treasury: {Util.SilverFmt.Format(silver)} silver + {stacks} item stack(s) + {pend} pending WOULD be removed");
        }

        // The pieces no per-store purge covers; inside the durable operation so a crash resumes and no refund resurrects them.
        private static void OwnershipWork(string user, bool commit, Action<string> reply, bool wholePlayer)
        {
            if (!commit)
            {
                reply($"  pending transactions: {Transactions.KmhTransactionRepository.PendingCountFor(user)} WOULD be closed (no refund to them; a trade partner's side is finished or returned)");
                reply($"  unacked deliveries: {Features.Delivery.DeliveryStore.OwedFor(user).Count} WOULD be dropped");
                if (wholePlayer) reply($"  mailbox: {Features.Mail.MailStore.CountFor(user)} message(s) WOULD be removed (others' attachments returned to them)");
                return;
            }
            reply($"  pending transactions: {Transactions.KmhTransactionRepository.AbortAllFor(user)} closed (no refund to them; a trade partner's side is finished or returned)");
            reply($"  unacked deliveries: {Features.Delivery.DeliveryStore.PurgeUser(user)} dropped");
            if (wholePlayer)
            {
                (int removed, int burned, int returned) = Features.Mail.MailStore.PurgeUser(user);
                reply($"  mailbox: {removed} message(s) removed ({burned} own attachment(s) burned, {returned} returned to their senders)");
            }
        }

        private static void NonEconomyWork(string user, bool commit, Action<string> reply)
        {
            string g = Features.Guilds.GuildStore.CurrentGuildOf(user);
            string guild = string.IsNullOrEmpty(g) ? "(none)" : g;
            // Said out loud, because Verify only checks economy and site data and would miss a failed leave.
            if (commit && !string.IsNullOrEmpty(g))
            {
                bool left = Features.Guilds.GuildStore.LeaveForReset(user, out string heir, out string leaveErr);
                guild += left ? (heir != null ? $" - removed, ownership passed to {heir}" : " - removed")
                              : $" - [WARN] leave failed ({leaveErr}), still a member";
                if (left) TellHeir(heir, user, g);
            }
            else if (!string.IsNullOrEmpty(g) && Eq(Features.Guilds.GuildStore.RankOf(user), Features.Guilds.Dto.GuildMemberDto.RankOwner))
                guild += " - Owner: ownership WOULD pass to the senior member";
            reply($"  guild: {guild}");
            (int sites, int pawns) = Features.Sites.SiteStore.PurgeOwner(user, dryRun: !commit);
            reply($"  sites owned: {sites}{(commit ? " removed" : "")} ({pawns} pawn-worker assignment(s); client pawns NOT deleted)");
            // Their pawns no longer exist, so they must not keep producing at other owners' sites.
            int foreignWorker = Features.Sites.SiteStore.RemoveWorkerEverywhere(user, dryRun: !commit);
            reply($"  worker slots at other sites: {foreignWorker}{(commit ? " dropped" : " WOULD drop")} (those sites stay; client recalls the pawn)");
            bool stats = commit && Features.PlayerStats.PlayerStatsStore.RemoveUser(user);
            bool rep = commit && Features.Reputation.ReputationStore.RemoveUser(user);
            // Notifications are the notice queue, not Player Mail; the mailbox is cleared by OwnershipWork.
            int notices = commit ? Features.Notifications.NotificationStore.ClearUser(user) : Features.Notifications.NotificationStore.PeekForUser(user).Count;
            bool linkSaved = !commit || Features.LinkedAccounts.LinkedAccountsStore.Unlink(user);
            reply($"  standings {(stats ? "removed" : commit ? "none" : "WOULD remove")} · reputation {(rep ? "removed" : commit ? "none" : "WOULD remove")} · notifications {notices}{(commit ? " cleared" : "")} · Discord link {(commit ? (linkSaved ? "removed" : "removed, NOT saved yet") : "WOULD remove")}");
        }

        private static bool Bad(string user, string cmd, Action<string> reply)
        {
            if (string.IsNullOrEmpty(user)) { reply($"Usage: kmh {cmd} <user> <dry|confirm>"); return true; }
            return false;
        }

        private static void Head(string cmd, string user, bool commit, Action<string> reply)
            => reply($"=== {cmd} '{user}' [{(commit ? "CONFIRM" : "dry-run")}] ===");

        private static bool Backup(string name, Action<string> reply)
        {
            if (Persistence.KmhDataBackup.TryCreate(name, out string dir, out string err)) { reply($"  backup: {dir}"); return true; }
            reply($"  [ABORT] backup failed ({err}) - no changes made.");
            return false;
        }

        private static bool Finish(string user, bool commit, Action<string> reply, Action repush)
        {
            if (!commit) { Tail(commit, reply); return false; }
            repush();
            if (Features.Economy.KmhEconomyReset.Resetting(user))
            {
                reply("  [NOT FINISHED] a step could not be written down - the economy stays paused and the cleanup is retried automatically.");
                return false;
            }
            Verify(user, reply);
            ServerLog.Warn($"kmh player cleanup applied for '{user}'.");
            return true;
        }

        // The target's own records go; sale tax filed under a seller is the pool's or a guild's, so it is paid there or kept.
        internal static void ClearRecovery(string user, bool commit, Action<string> reply)
        {
            System.Collections.Generic.List<Features.Recovery.Dto.RecoveryRecord> recs = Features.Recovery.RecoveryStore.ForUser(user);
            reply($"  recovery records: {recs.Count}{(commit ? " cleared:" : "")}");
            if (!commit) return;
            foreach (Features.Recovery.Dto.RecoveryRecord r in recs)
                if (Features.Recovery.RecoveryStore.IsSaleTax(r) && Features.Recovery.RecoveryPrune.IsHeld(r))
                { Features.Recovery.RecoveryStore.Retry(r.Id, out string poolMsg); reply("    " + poolMsg); }
            int shown = 0;
            foreach (Features.Recovery.Dto.RecoveryRecord r in recs) { if (shown++ >= 10) { reply($"    ... +{recs.Count - 10} more"); break; } reply("    - " + Features.Recovery.RecoveryStore.Describe(r)); }
            Features.Recovery.RecoveryStore.ClearUser(user, keepSaleTax: true);
        }

        internal static bool FinishForTest(string user, Action<string> reply) => Finish(user, true, reply, () => { });

        private static void Tail(bool commit, Action<string> reply)
        {
            if (!commit) reply("  (dry-run - nothing changed; run with 'confirm')");
        }

        private static void Verify(string user, Action<string> reply)
        {
            (int mp, _) = Features.Marketplace.MarketplaceStore.AdminPurgeSeller(user, dryRun: true);
            (long silver, int stacks, int pend) = Features.Treasury.TreasuryStore.PersonalSummary(user);
            int rec = Features.Recovery.RecoveryStore.ForUser(user).Count;
            int aucSeller = 0; foreach (Features.Auctions.Dto.AuctionDto a in Features.Auctions.AuctionStore.AllForAdmin()) if (Eq(a?.SellerUsername, user)) aucSeller++;
            int wantBuyer = 0; foreach (Features.WantBoard.Dto.WantDto w in Features.WantBoard.WantStore.AllForAdmin()) if (Eq(w?.BuyerUsername, user)) wantBuyer++;
            (int sites, _) = Features.Sites.SiteStore.PurgeOwner(user, dryRun: true);
            int fworker = Features.Sites.SiteStore.RemoveWorkerEverywhere(user, dryRun: true);
            bool clean = mp == 0 && silver == 0 && stacks == 0 && pend == 0 && rec == 0 && aucSeller == 0 && wantBuyer == 0 && sites == 0 && fworker == 0;
            reply(clean
                ? "  verify: OK - no residual owned economy/site data for this player."
                : $"  verify: RESIDUAL - mp={mp} silver={silver} items={stacks} pending={pend} auc(seller)={aucSeller} want(buyer)={wantBuyer} sites={sites} worker={fworker} recovery={rec} (re-run/investigate).");
            Residual(user, reply);
        }

        // Multi-party refs a wipe must NOT auto-delete (would punish innocent third parties) - report for targeted handling.
        public static void Residual(string user, Action<string> reply)
        {
            (int posted, int claimed) = Features.Quests.QuestStore.CountForUser(user);
            int gq = Features.World.WorldStore.GlobalQuestContributionsOf(user);
            int bids = 0; foreach (Features.Auctions.Dto.AuctionDto a in Features.Auctions.AuctionStore.AllForAdmin()) if (Eq(a?.HighBidder, user)) bids++;
            if (posted + claimed + gq + bids == 0) return;
            reply($"  still referenced (multi-party, NOT auto-wiped): quests posted {posted}/claimed {claimed}, global-quest contributions {gq}, auction high-bids {bids}.");
            reply("    handle specific ones with 'kmh cancel quest|auction <id>' (refunds all parties correctly).");
        }

        private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
