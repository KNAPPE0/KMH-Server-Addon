using System.Collections.Generic;

namespace KMHServerAddon.SubProtocol
{
    // Tokens are added, never renamed or repurposed: one means the same thing for the life of the protocol.
    internal static class KmhCapabilities
    {
        public const string DecimalPrices = "decimal_prices";
        public const string WealthFlag = "wealth_flag";
        public const string WorldEventEnd = "world_event_end";
        public const string ConfigMigration = "config_migration";
        public const string Roadworks = "roadworks";
        public const string Frontier = "frontier";
        // Without this token a client must not push item metadata - the facts would land nowhere.
        public const string SiteMeta = "site_meta";
        // Advertised so an older client never offers the button, rather than offering one nothing answers.
        public const string ConfigEditor = "config_editor";
        // Gates the kmh.federation.* kinds; a server without it speaks only the older guild treasury.
        public const string Federation = "federation";
        // Wants priced in milli-silver: without it a client posts whole silver, which an older server reads.
        public const string WantDecimalPrices = "want_decimal_prices";
        // Verifies v2 join tickets, so a client asks Global for the one that carries the verified Discord link.
        public const string JoinTicketV2 = "join-ticket-v2";
        // Checks the address a v3 ticket names when Global could not, so a player is verified on any address of this server.
        public const string JoinTicketV3 = "join-ticket-v3";
        // Only while this server's Discord is on: only then does it ask a player to use their Discord link here.
        public const string DiscordLinks = "discord_links";

        // This server sends its FourthSpeed switch in the hello's disabled list; without it a client keeps RimWorld's rule.
        public const string FourthSpeed = "fourth_speed";

        // Both ways: this server keeps quest-site records, and a client declaring it sends its list and draws the others'.
        public const string QuestSites = "quest_sites";

        // Takes prices in thousandths beside the whole-silver values.
        public const string ItemPrices = "item_prices";

        // A player may destroy goods in their own vault.
        public const string TreasuryDiscard = "treasury_discard";

        private static readonly List<string> _all = new List<string>
        {
            ItemPrices,
            TreasuryDiscard,
            JoinTicketV2,
            JoinTicketV3,
            FourthSpeed,
            ConfigEditor,
            Federation,
            WantDecimalPrices,
            DecimalPrices,
            WealthFlag,
            WorldEventEnd,
            ConfigMigration,
            Roadworks,
            Frontier,
            SiteMeta,
            QuestSites,
            Features.Enforcement.EnforcementAdmission.Capability,
        };

        // The client acknowledges RWT gifts to this server's transfer journal only when the journal is running.
        public const string RwtTransfers = "rwt_transfers";

        // This server hands an accepted counter-offer over itself.
        public const string TradeDelivery = "trade_delivery";

        // Market payments and purchases are held until the save after the client's mark.
        public const string RwtMarket = "rwt_market";

        public static string Manifest
            => string.Join(",", _all)
               + (Features.LinkedAccounts.DiscordIdentity.ServerUsesDiscord ? "," + DiscordLinks : "")
#if RWT_RT
               + (Patches.Patch_PM_Transfers_Journal.Applied ? "," + RwtTransfers + "," + TradeDelivery : "")
               + (Patches.KmhRwtMarket.Applied ? "," + RwtMarket : "")
#endif
               ;
    }
}
