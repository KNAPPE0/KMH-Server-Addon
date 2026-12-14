using System;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Maintenance
{
    // Every board a wipe or a season reset can change, sent again to every connected player: one list, so neither
    // path forgets one (a wipe burns quests and road projects too).
    internal static class KmhRepush
    {
        // A stale view is cosmetic, so one failing broadcast never stops the rest.
        public static void All()
        {
            Safe(() => Features.Marketplace.MarketplaceHandler.BroadcastSnapshot());
            Safe(() => Features.Auctions.AuctionHandler.BroadcastSnapshot());
            Safe(() => Features.WantBoard.WantHandler.BroadcastSnapshot());
            Safe(() => Features.Quests.QuestHandler.BroadcastSnapshot());
            Safe(() => Features.Sites.SiteHandler.BroadcastSnapshot());
            Safe(() => Features.Roadworks.RoadworksHandler.BroadcastSnapshot());
            Safe(() => Features.Reputation.ReputationHandler.BroadcastSnapshot());
            Safe(() => Features.World.WorldHandler.BroadcastSnapshot());
            Safe(() => Features.PlayerStats.PlayerStatsHandler.BroadcastSnapshot());
            Safe(() => Features.LinkedAccounts.LinkedAccountsHandler.BroadcastSnapshot());
            Safe(() => Features.Guilds.GuildHandler.BroadcastAll());
            Safe(() => Features.Seasons.SeasonHandler.Broadcast());
            Safe(() => KmhRouter.BroadcastToVerified(KmhProtocol.Kind.TreasurySnapshot,
                                                     u => Features.Treasury.TreasuryStore.GetSnapshotFor(u)));
        }

        private static void Safe(Action a)
        {
            try { a(); } catch (Exception ex) { ServerLog.Warn($"Re-push step failed: {ex.Message}"); }
        }
    }
}
