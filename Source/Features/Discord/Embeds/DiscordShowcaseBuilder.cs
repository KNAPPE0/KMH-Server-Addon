using System;
using System.Collections.Generic;
using Kmh.Discord.Wire;
using KMHServerAddon.Util;
using KMHServerAddon.Features.ItemLabels;
using KMHServerAddon.Features.LinkedAccounts;
using KMHServerAddon.Features.Marketplace.Dto;

namespace KMHServerAddon.Features.Discord
{
    // The card both player boards share: the title names the linked Discord account, the tagline sits under it.
    internal static class DiscordBoardCard
    {
        // Discord's own embed field cap.
        internal const int MaxFields = 25;

        // Every part is player text, escaped like a name, or "[x](url)" would post as a disguised link.
        internal static KmhEmbedSpecBuilder Start(string title, string username, uint color, string tagline)
        {
            string discord = LinkedAccountsStore.TryGetLink(username, out string d) ? d : "";
            KmhEmbedSpecBuilder eb = new KmhEmbedSpecBuilder()
                .WithTitle(DiscordText.SafeName(title) + (string.IsNullOrEmpty(discord) ? "" : "  ·  " + DiscordText.SafeName(discord)))
                .WithColor(color)
                .WithCurrentTimestamp();
            if (!string.IsNullOrEmpty(tagline)) eb.WithDescription($"_{DiscordText.SafeName(tagline)}_");
            return eb;
        }

        internal static string Footer(int shown, int total, string one, string many, string order)
            => total > shown ? $"Showing {shown} of {total} {many} ({order}) · refreshed"
                             : $"{total} {(total == 1 ? one : many)} · refreshed";
    }

    internal static class DiscordShowcaseBuilder
    {
        internal static List<MarketplaceListing> ListingsBy(List<MarketplaceListing> listings, string seller)
            => listings == null ? new List<MarketplaceListing>()
             : listings.FindAll(l => string.Equals(l.SellerUsername, seller, StringComparison.OrdinalIgnoreCase));

        public static KmhEmbedSpec Build(string username, string tagline, List<MarketplaceListing> listings)
        {
            KmhEmbedSpecBuilder eb = DiscordBoardCard.Start($"{username}'s marketplace", username, 0xFFC461, tagline);
            if (listings == null || listings.Count == 0)
            {
                eb.AddField("Listings", "_No active listings._", inline: false);
                eb.WithFooter("Use !kmh-sell here (or post in-game) to add listings, then !kmh-showcase to refresh");
                return eb.Build();
            }

            // Cheapest first, so a seller over the field cap still shows their best prices rather than an arbitrary 25.
            List<MarketplaceListing> sorted = new List<MarketplaceListing>(listings);
            sorted.Sort((a, b) => a.UnitPriceSilver.CompareTo(b.UnitPriceSilver));
            int show = Math.Min(DiscordBoardCard.MaxFields, sorted.Count);
            for (int i = 0; i < show; i++)
            {
                MarketplaceListing l = sorted[i];
                string label = ItemLabelCache.LabelFor(l.ItemDefName, l.StuffDefName, l.QualityIndex);
                eb.AddField($"{DiscordItemIconMap.EmojiFor(l.ItemDefName)} #{l.Id} · {DiscordText.Escape(label)}",
                    $"**{l.RemainingQty}**× @ `{SilverFmt.Format(l.UnitPriceSilver)}/ea`\n`!kmh-buy {l.Id}`", inline: true);
            }
            eb.WithFooter(DiscordBoardCard.Footer(show, sorted.Count, "listing", "listings", "cheapest first"));
            return eb.Build();
        }
    }

    internal static class DiscordWtbBuilder
    {
        public static KmhEmbedSpec Build(string username, string tagline, List<DiscordUserState.WtbEntry> entries)
        {
            KmhEmbedSpecBuilder eb = DiscordBoardCard.Start($"{username} is buying", username, 0xBA84F6, tagline);
            if (entries == null || entries.Count == 0)
            {
                eb.AddField("Wanted", "_Empty list - add entries with `!kmh-wtb add <item> <qty> <max-price>`._", inline: false);
                return eb.Build();
            }

            List<DiscordUserState.WtbEntry> sorted = new List<DiscordUserState.WtbEntry>(entries);
            sorted.Sort((a, b) => b.AddedUtcTicks.CompareTo(a.AddedUtcTicks));
            int show = Math.Min(DiscordBoardCard.MaxFields, sorted.Count);
            for (int i = 0; i < show; i++)
            {
                DiscordUserState.WtbEntry e = sorted[i];
                eb.AddField($"{DiscordItemIconMap.EmojiFor(e.ItemDefName)} {DiscordText.Escape(ItemLabelCache.LabelFor(e.ItemDefName))}",
                    $"Up to **{e.MaxQty:N0}**× @ `≤{e.MaxUnitPriceSilver:N0}s`/ea", inline: true);
            }
            eb.WithFooter(DiscordBoardCard.Footer(show, sorted.Count, "entry", "entries", "newest first"));
            return eb.Build();
        }
    }
}
