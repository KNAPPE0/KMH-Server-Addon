using System;
using System.Collections.Generic;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.Maintenance
{
    // Each store is isolated so one failed flush cannot block the rest.
    internal static class KmhDataFlush
    {
        // Held by boot until every store has loaded: a store that never loaded saves as empty over its file.
        private static volatile bool _loading;
        internal static void HoldUntilLoaded() => _loading = true;
        internal static void StoresLoaded() => _loading = false;
        // Still true after a start that died part-way through loading: every store save is then an empty copy.
        internal static bool StoresLoading => _loading;

        // Every saver reports its write: one counted as done without asking is the report an owner trusts before
        // pulling the plug, and a season reset closing over a store that never reached disk.
        public static int FlushAll(Action<string> onError = null)
        {
            if (_loading)
            {
                const string held = "force-save: skipped - Colony Nexus has not finished loading KMH-Data, so a save now would write empty stores over it";
                if (onError != null) onError(held); else ServerLog.Warn(held);
                return 0;
            }
            int ok = 0;
            foreach ((string name, Func<bool> save) in Savers())
            {
                string msg = null;
                try
                {
                    if (save()) ok++;
                    else msg = $"force-save: {name} could not be written - that data is NOT on disk";
                }
                catch (Exception ex) { msg = $"force-save: {name} failed: {ex.Message}"; }
                if (msg == null) continue;
                if (onError != null) onError(msg); else ServerLog.Warn(msg);
            }
            return ok;
        }

        // Types actually covered by FlushAll, taken from the delegates themselves so the list can't lie.
        public static HashSet<Type> CoveredTypes()
        {
            HashSet<Type> set = new HashSet<Type>();
            foreach ((string _, Func<bool> save) in Savers())
                if (save?.Method?.DeclaringType != null) set.Add(save.Method.DeclaringType);
            return set;
        }

        private static IEnumerable<(string, Func<bool>)> Savers()
        {
            yield return ("LinkedAccounts", Features.LinkedAccounts.LinkedAccountsStore.SaveToDisk);
            yield return ("Bans",           Features.Moderation.BanStore.SaveToDisk);
            yield return ("EconomyGuard",   Features.Moderation.KmhEconomyGuard.SaveToDisk);
            yield return ("PlayerStats",    Features.PlayerStats.PlayerStatsStore.SaveToDisk);
            yield return ("Colonists",      Features.PlayerStats.PlayerStatsStore.SaveColonistsToDisk);
            yield return ("Treasury",       Features.Treasury.TreasuryStore.SaveToDisk);
            yield return ("Marketplace",    Features.Marketplace.MarketplaceStore.SaveToDisk);
            yield return ("Quests",         Features.Quests.QuestStore.SaveToDisk);
            yield return ("Guilds",         Features.Guilds.GuildStore.SaveToDisk);
            yield return ("Reputation",     Features.Reputation.ReputationStore.SaveToDisk);
            yield return ("Sites",          Features.Sites.SiteStore.SaveToDisk);
            yield return ("SiteCatalog",    Features.Sites.SiteCatalogStore.SaveToDisk);
            yield return ("World",          Features.World.WorldStore.SaveToDisk);
            yield return ("Auctions",       Features.Auctions.AuctionStore.SaveToDisk);
            yield return ("WantBoard",      Features.WantBoard.WantStore.SaveToDisk);
            yield return ("Notifications",  Features.Notifications.NotificationStore.SaveToDisk);
            yield return ("Seasons",        Features.Seasons.SeasonStore.SaveToDisk);
            yield return ("Mail",           Features.Mail.MailStore.SaveToDisk);
            yield return ("ChatModeration", Features.Chat.ChatModerationStore.SaveToDisk);
            yield return ("Chat",           Features.Chat.ChatStore.SaveToDisk);
            yield return ("Recovery",       Features.Recovery.RecoveryStore.SaveToDisk);
            yield return ("ConnectedTreasury", Features.Global.Treasury.ConnectedTreasuryStore.SaveToDisk);
            yield return ("FederatedGuilds", Features.Global.Guilds.FederatedGuildStore.SaveToDisk);
            yield return ("FederationOutbox", Features.Global.Federation.FederationOutbox.SaveToDisk);
            yield return ("Delivery",       Features.Delivery.DeliveryStore.SaveToDisk);
            yield return ("RwtTransfers",   Features.Transfers.KmhRwtTransfers.SaveToDisk);
            yield return ("EconomyReset",   Features.Economy.EconomyResetStore.SaveToDisk);
            yield return ("Policies",       Policy.KmhPolicyStore.SaveToDisk);
            yield return ("ItemLabels",     Features.ItemLabels.ItemLabelCache.SaveToDisk);
            yield return ("DiscordUserState", Features.Discord.DiscordUserState.SaveToDisk);
            yield return ("Ledger",         Persistence.TransactionLedger.Flush);
            yield return ("Roadworks",      Features.Roadworks.RoadworksStore.SaveToDisk);
            yield return ("QuestSites",     Features.World.QuestSiteStore.SaveToDisk);
            yield return ("Frontier",       Features.Frontier.KmhWorldDirector.SaveToDisk);
            yield return ("Transactions",   Transactions.KmhTransactionRepository.SaveToDisk);
            yield return ("GuildContributions", Features.Guilds.Contributions.KmhGuildContributionLedger.SaveToDisk);
        }
    }
}
