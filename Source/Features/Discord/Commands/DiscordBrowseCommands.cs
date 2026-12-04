using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Kmh.Discord.Wire;
using KMHServerAddon.Features.ItemLabels;
using KMHServerAddon.Features.LinkedAccounts;
using KMHServerAddon.Util;
using KMHServerAddon.Features.Marketplace;
using KMHServerAddon.Features.Marketplace.Dto;
using KMHServerAddon.Features.Quests;
using KMHServerAddon.Features.Quests.Dto;
using KMHServerAddon.Features.Treasury;
using KMHServerAddon.Features.Treasury.Dto;

namespace KMHServerAddon.Features.Discord
{
    // An unlinked caller resolves to no username, which is what limits them to public listings and quests.
    internal static class DiscordBrowseCommands
    {
        private const int PageSize = 8;

        // A search scans tens of thousands of labels, so the query is cut to a label's length.
        internal static string CapQuery(string q)
            => q != null && q.Length > Util.KmhSafe.MaxLabelLength ? q.Substring(0, Util.KmhSafe.MaxLabelLength) : q;

        public static async Task<bool> TryHandleAsync(KmhDiscordMessage raw, string cmd, string[] parts)
        {
            switch (cmd)
            {
                case "kmh-market":
                case "kmh-shop":
                case "kmh-listings":
                    await HandleMarket(raw, parts).ConfigureAwait(false);
                    return true;
                case "kmh-quests":
                case "kmh-questboard":
                    await HandleQuests(raw, parts).ConfigureAwait(false);
                    return true;
                case "kmh-treasury":
                case "kmh-vault":
                case "kmh-wallet":
                    await HandleTreasury(raw).ConfigureAwait(false);
                    return true;
                case "kmh-find":
                case "kmh-search":
                    await HandleFind(raw, parts).ConfigureAwait(false);
                    return true;
                case "kmh-compare":
                case "kmh-price":
                case "kmh-prices":
                    await HandleCompare(raw, parts).ConfigureAwait(false);
                    return true;
                case "kmh-history":
                case "kmh-txn":
                case "kmh-log":
                    await HandleHistory(raw, parts).ConfigureAwait(false);
                    return true;
                case "kmh-items":
                case "kmh-catalog":
                    await HandleCatalog(raw, parts).ConfigureAwait(false);
                    return true;
                default:
                    return false;
            }
        }

        private static async Task HandleMarket(KmhDiscordMessage raw, string[] parts)
        {
            string callerUser = DiscordCommandUtil.LinkedUsername(raw);
            // The public view: the reply lands in a channel, where a guild's own listings must not show.
            MarketplaceSnapshot snap = MarketplaceStore.BuildSnapshot("");
            List<MarketplaceListing> rows = snap?.Listings ?? new List<MarketplaceListing>();

            int  page    = 1;
            bool myOnly  = false;
            if (parts.Length >= 2)
            {
                if (string.Equals(parts[1], "mine", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(callerUser))
                    {
                        await raw.Channel.SendMessageAsync(
                            "Link your Discord first (`!kmh-link <code>` after running `/kmh link` in-game) " +
                            "to filter by your own listings.")
                            .ConfigureAwait(false);
                        return;
                    }
                    myOnly = true;
                    rows = DiscordShowcaseBuilder.ListingsBy(rows, callerUser);
                }
                else if (int.TryParse(parts[1], out int p) && p > 0)
                {
                    page = p;
                }
            }

            rows.Sort((a, b) =>
            {
                int byItem = string.Compare(a.ItemDefName, b.ItemDefName, StringComparison.OrdinalIgnoreCase);
                return byItem != 0 ? byItem : a.UnitPriceSilver.CompareTo(b.UnitPriceSilver);
            });

            KmhEmbedSpecBuilder eb = new KmhEmbedSpecBuilder()
                .WithTitle(myOnly ? "Your listings" : "Marketplace")
                .WithColor(0xFFC461);

            if (rows.Count == 0)
            {
                eb.WithDescription(myOnly
                    ? "_You have no open listings._"
                    : "_No open listings on the server right now._");
                await raw.Channel.SendMessageAsync(embed: eb.Build()).ConfigureAwait(false);
                return;
            }

            int totalPages = Math.Max(1, (rows.Count + PageSize - 1) / PageSize);
            if (page > totalPages) page = totalPages;
            int skip = (page - 1) * PageSize;

            int  end   = Math.Min(skip + PageSize, rows.Count);
            int  shown = end - skip;
            for (int i = skip; i < end; i++)
            {
                MarketplaceListing l = rows[i];
                string expiry = FormatExpiry(l.ExpiresUtcTicks);
                string label  = ItemLabelCache.LabelFor(l.ItemDefName, l.StuffDefName, l.QualityIndex);
                string emoji  = DiscordItemIconMap.EmojiFor(l.ItemDefName);
                eb.AddField(
                    $"{emoji} #{l.Id} · {DiscordText.Escape(label)}",
                    $"**{l.RemainingQty}**× @ `{SilverFmt.Format(l.UnitPriceSilver)}/ea` · total `{SilverFmt.Format((long)l.UnitPriceSilver * l.RemainingQty)}`\n" +
                    $"by **{DiscordText.SafeName(l.SellerUsername)}** · {expiry}",
                    inline: false);
            }

            string footer = totalPages > 1
                ? $"Showing {shown} of {rows.Count} listings · page {page}/{totalPages} (try `!kmh-market {Math.Min(totalPages, page + 1)}`)"
                : $"Showing {shown} listing{(shown == 1 ? "" : "s")}";
            eb.WithFooter(footer);
            eb.WithDescription("_`!kmh-market mine` to filter to your own listings._");

            await raw.Channel.SendMessageAsync(embed: eb.Build()).ConfigureAwait(false);
        }

        private static async Task HandleQuests(KmhDiscordMessage raw, string[] parts)
        {
            // The public view: the reply lands in a shared channel, where a guild-only quest must not appear.
            QuestSnapshot snap = QuestStore.BuildSnapshot("");
            List<QuestEntry> rows = snap?.Quests ?? new List<QuestEntry>();

            List<QuestEntry> open = new List<QuestEntry>();
            foreach (QuestEntry q in rows)
            {
                if (q.State == QuestEntry.StateOpen) open.Add(q);
            }

            int page = 1;
            if (parts.Length >= 2 && int.TryParse(parts[1], out int p) && p > 0) page = p;

            KmhEmbedSpecBuilder eb = new KmhEmbedSpecBuilder()
                .WithTitle("Quest board")
                .WithColor(0x8CDC8C);

            if (open.Count == 0)
            {
                eb.WithDescription("_No open quests on the board right now._");
                await raw.Channel.SendMessageAsync(embed: eb.Build()).ConfigureAwait(false);
                return;
            }

            open.Sort((a, b) => b.PostedUtcTicks.CompareTo(a.PostedUtcTicks));

            int totalPages = Math.Max(1, (open.Count + PageSize - 1) / PageSize);
            if (page > totalPages) page = totalPages;
            int skip = (page - 1) * PageSize;
            int end  = Math.Min(skip + PageSize, open.Count);

            for (int i = skip; i < end; i++)
            {
                QuestEntry q = open[i];
                string kindLabel = q.Kind == QuestEntry.KindBounty ? "Bounty" : "Deliver";
                string title     = string.IsNullOrEmpty(q.Title) ? "(no title)" : DiscordText.SafeName(q.Title);
                string body      = $"**{kindLabel}** · bounty `{SilverFmt.Format(q.BountySilver)}` · by **{DiscordText.SafeName(q.PosterUsername)}**";
                if (q.Kind == QuestEntry.KindDeliverItem && !string.IsNullOrEmpty(q.TargetItemDefName))
                {
                    body += $"\nTarget: **{q.TargetItemQty}**× {DiscordText.Escape(ItemLabelCache.LabelFor(q.TargetItemDefName))}";
                }
                if (!string.IsNullOrEmpty(q.Description))
                {
                    body += $"\n{DiscordText.Escape(Util.KmhSafe.Clip(q.Description, 200))}";
                }
                body += $"\n_{FormatExpiry(q.ExpiresUtcTicks)}_";
                eb.AddField($"#{q.Id} · {title}", body, inline: false);
            }

            int shown = end - skip;
            string footer = totalPages > 1
                ? $"Showing {shown} of {open.Count} open quests · page {page}/{totalPages} (try `!kmh-quests {Math.Min(totalPages, page + 1)}`)"
                : $"Showing {shown} open quest{(shown == 1 ? "" : "s")}";
            eb.WithFooter(footer);

            await raw.Channel.SendMessageAsync(embed: eb.Build()).ConfigureAwait(false);
        }

        private static async Task HandleTreasury(KmhDiscordMessage raw)
        {
            await DiscordIdentity.ConfirmAsync(raw?.Author?.Id ?? 0, DiscordIdentity.Act).ConfigureAwait(false);
            string callerUser = DiscordCommandUtil.LinkedUsername(raw, DiscordIdentity.Act);
            if (string.IsNullOrEmpty(callerUser))
            {
                await raw.Channel.SendMessageAsync(DiscordCommandUtil.NotLinkedRefusal(DiscordIdentity.Unlinked, "to view your treasury"))
                    .ConfigureAwait(false);
                return;
            }

            TreasurySnapshot t = TreasuryStore.GetSnapshotFor(callerUser);
            KmhEmbedSpecBuilder eb = new KmhEmbedSpecBuilder()
                .WithTitle($"Treasury · {callerUser}")
                .WithColor(0xBA84F6);

            if (t == null)
            {
                eb.WithDescription("_No treasury found for this account._");
                await raw.Channel.SendMessageAsync(embed: eb.Build()).ConfigureAwait(false);
                return;
            }

            string ownerLabel = t.IsGuildOwned ? $"guild ({DiscordText.Escape(t.OwnerKey)})" : "personal vault";
            eb.WithDescription(
                $"Owner: **{ownerLabel}**\n" +
                $"Silver: **{t.SilverBalance:N0}s** _(lifetime in: {t.LifetimeSilverIn:N0}, out: {t.LifetimeSilverOut:N0})_");

            if (t.Items != null && t.Items.Count > 0)
            {
                List<KeyValuePair<string, int>> items = new List<KeyValuePair<string, int>>(t.Items);
                items.Sort((a, b) => b.Value.CompareTo(a.Value));
                int max = Math.Min(20, items.Count);
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.Append("```\n");
                for (int i = 0; i < max; i++)
                {
                    sb.Append(items[i].Value.ToString().PadLeft(6))
                      .Append("× ")
                      .Append(DiscordText.InCode(ItemLabelCache.LabelFor(items[i].Key)))
                      .Append('\n');
                }
                if (items.Count > max) sb.Append("… and ").Append(items.Count - max).Append(" more\n");
                sb.Append("```");
                eb.AddField("Items", sb.ToString(), inline: false);
            }
            else
            {
                eb.AddField("Items", "_None._", inline: false);
            }

            await raw.Channel.SendMessageAsync(embed: eb.Build()).ConfigureAwait(false);
        }

        private static async Task HandleFind(KmhDiscordMessage raw, string[] parts)
        {
            if (parts.Length < 2)
            {
                await raw.Channel.SendMessageAsync(
                    "Usage: `!kmh-find <query>` - search open listings by item name or defName.")
                    .ConfigureAwait(false);
                return;
            }
            string query = CapQuery(DiscordCommandUtil.JoinFrom(parts, 1).Trim());
            if (string.IsNullOrEmpty(query)) return;

            MarketplaceSnapshot snap = MarketplaceStore.BuildSnapshot("");
            List<MarketplaceListing> hits = new List<MarketplaceListing>();
            if (snap?.Listings != null)
            {
                foreach (MarketplaceListing l in snap.Listings)
                {
                    string label = ItemLabelCache.LabelFor(l.ItemDefName, l.StuffDefName, l.QualityIndex);
                    bool matchLabel  = label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    bool matchDef    = l.ItemDefName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (matchLabel || matchDef) hits.Add(l);
                }
            }

            KmhEmbedSpecBuilder eb = new KmhEmbedSpecBuilder()
                .WithTitle($"Search: {DiscordText.SafeName(query)}")
                .WithColor(0xFFC461);

            if (hits.Count == 0)
            {
                eb.WithDescription($"_No open listings match `{DiscordText.InCode(query)}`._");
                await raw.Channel.SendMessageAsync(embed: eb.Build()).ConfigureAwait(false);
                return;
            }

            hits.Sort((a, b) => a.UnitPriceSilver.CompareTo(b.UnitPriceSilver));
            int max = Math.Min(PageSize, hits.Count);
            for (int i = 0; i < max; i++)
            {
                MarketplaceListing l = hits[i];
                eb.AddField(
                    $"{DiscordItemIconMap.EmojiFor(l.ItemDefName)} #{l.Id} · {DiscordText.Escape(ItemLabelCache.LabelFor(l.ItemDefName, l.StuffDefName, l.QualityIndex))}",
                    $"**{l.RemainingQty}**× @ `{SilverFmt.Format(l.UnitPriceSilver)}/ea` · by **{DiscordText.SafeName(l.SellerUsername)}** · {FormatExpiry(l.ExpiresUtcTicks)}",
                    inline: false);
            }
            eb.WithFooter(hits.Count > max
                ? $"Showing {max} cheapest of {hits.Count} matches - narrow your query for more"
                : $"Showing {max} match{(max == 1 ? "" : "es")}");
            await raw.Channel.SendMessageAsync(embed: eb.Build()).ConfigureAwait(false);
        }

        private static async Task HandleCompare(KmhDiscordMessage raw, string[] parts)
        {
            if (parts.Length < 2)
            {
                await raw.Channel.SendMessageAsync(
                    "Usage: `!kmh-compare <item>` - price summary + 5 cheapest active listings.\n" +
                    "Example: `!kmh-compare plasteel`")
                    .ConfigureAwait(false);
                return;
            }
            string query = CapQuery(DiscordCommandUtil.JoinFrom(parts, 1).Trim());
            if (string.IsNullOrEmpty(query)) return;

            string defName = ItemLabelCache.ResolveDefNameByQuery(query, out List<string> candidates);
            if (defName == null)
            {
                if (candidates != null && candidates.Count > 1)
                {
                    await raw.Channel.SendMessageAsync(DiscordCommandUtil.AmbiguousItems(query, candidates)).ConfigureAwait(false);
                    return;
                }
                defName = query.Replace(' ', '_');
            }

            MarketplaceSnapshot snap = MarketplaceStore.BuildSnapshot("");
            List<MarketplaceListing> matches = new List<MarketplaceListing>();
            if (snap?.Listings != null)
            {
                foreach (MarketplaceListing l in snap.Listings)
                {
                    if (string.Equals(l.ItemDefName, defName, StringComparison.OrdinalIgnoreCase))
                        matches.Add(l);
                }
            }

            string label = ItemLabelCache.LabelFor(defName);
            string emoji = DiscordItemIconMap.EmojiFor(defName);
            KmhEmbedSpecBuilder eb = new KmhEmbedSpecBuilder()
                .WithTitle($"{emoji} Price compare · {DiscordText.Escape(label)}")
                .WithColor(0xFFC461);

            if (matches.Count == 0)
            {
                eb.WithDescription($"_No active listings for **{DiscordText.Escape(label)}**._");
                await raw.Channel.SendMessageAsync(embed: eb.Build()).ConfigureAwait(false);
                return;
            }

            matches.Sort((a, b) => a.UnitPriceSilver.CompareTo(b.UnitPriceSilver));
            int   min = matches[0].UnitPriceSilver;
            int   max = matches[matches.Count - 1].UnitPriceSilver;
            long  sum = 0;
            foreach (MarketplaceListing l in matches) sum += l.UnitPriceSilver;
            int   avg = (int)(sum / matches.Count);
            eb.WithDescription(
                $"**{matches.Count}** active listing(s) · cheapest **{min}s** · highest **{max}s** · avg **{avg}s**");

            int show = Math.Min(5, matches.Count);
            for (int i = 0; i < show; i++)
            {
                MarketplaceListing l = matches[i];
                eb.AddField(
                    $"#{l.Id} · `{SilverFmt.Format(l.UnitPriceSilver)}/ea",
                    $"**{l.RemainingQty}**× · total `{(long)l.UnitPriceSilver * l.RemainingQty}s` · by **{DiscordText.SafeName(l.SellerUsername)}** · `!kmh-buy {l.Id}`",
                    inline: false);
            }

            // Cheapest only, because Discord caps a message at 25 buttons and the rest carry a !kmh-buy id anyway.
            KmhComponentSpec components = DiscordBuyButton.BuildBuyComponents(matches[0]);
            await raw.Channel.SendMessageAsync(embed: eb.Build(), components: components).ConfigureAwait(false);
        }

        private static async Task HandleHistory(KmhDiscordMessage raw, string[] parts)
        {
            await DiscordIdentity.ConfirmAsync(raw?.Author?.Id ?? 0, DiscordIdentity.Act).ConfigureAwait(false);
            string callerUser = DiscordCommandUtil.LinkedUsername(raw, DiscordIdentity.Act);
            if (string.IsNullOrEmpty(callerUser))
            {
                await raw.Channel.SendMessageAsync(
                    "Link your Discord first to view your transaction history.")
                    .ConfigureAwait(false);
                return;
            }

            int count = 10;
            if (parts.Length >= 2 && int.TryParse(parts[1], out int n) && n > 0) count = Math.Min(25, n);

            TreasurySnapshot t = TreasuryStore.GetSnapshotFor(callerUser);
            KmhEmbedSpecBuilder eb = new KmhEmbedSpecBuilder()
                .WithTitle($"Recent transactions · {callerUser}")
                .WithColor(0xBA84F6);

            if (t == null || t.RecentTransactions == null || t.RecentTransactions.Count == 0)
            {
                eb.WithDescription("_No transactions yet._");
                await raw.Channel.SendMessageAsync(embed: eb.Build()).ConfigureAwait(false);
                return;
            }

            int total = t.RecentTransactions.Count;
            int take  = Math.Min(count, total);
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = total - 1; i >= total - take; i--)
            {
                TreasuryTransaction tx = t.RecentTransactions[i];
                string when = TryFormatRelative(tx.UtcTicks);
                string what = string.IsNullOrEmpty(tx.ItemDefName)
                    ? $"`{tx.Amount}s`"
                    : $"`{tx.Amount}× {DiscordText.InCode(ItemLabelCache.LabelFor(tx.ItemDefName))}`";
                string by = string.IsNullOrEmpty(tx.Username) ? "-" : tx.Username;
                sb.Append(when).Append(" · **").Append(tx.Kind).Append("** · ").Append(what);
                if (!string.Equals(by, callerUser, StringComparison.OrdinalIgnoreCase))
                    sb.Append(" · _by ").Append(DiscordText.Escape(by)).Append('_');
                if (!string.IsNullOrEmpty(tx.Note))
                    sb.Append(" · `").Append(DiscordText.InCode(tx.Note)).Append('`');
                sb.Append('\n');
            }
            eb.WithDescription(sb.ToString());
            if (total > take)
                eb.WithFooter($"{total - take} older entries truncated");

            await raw.Channel.SendMessageAsync(embed: eb.Build()).ConfigureAwait(false);
        }

        private static async Task HandleCatalog(KmhDiscordMessage raw, string[] parts)
        {
            int count = ItemLabelCache.Count;
            KmhEmbedSpecBuilder eb = new KmhEmbedSpecBuilder()
                .WithTitle($"Item catalog · {count} known defNames")
                .WithColor(0xBA84F6);

            if (count == 0)
            {
                eb.WithDescription(
                    "_No labels cached yet - at least one patch-mod client must connect first " +
                    "to push the local DefDatabase catalog._");
                await raw.Channel.SendMessageAsync(embed: eb.Build()).ConfigureAwait(false);
                return;
            }

            string query = parts.Length >= 2 ? CapQuery(DiscordCommandUtil.JoinFrom(parts, 1).Trim()) : "";
            List<KeyValuePair<string, string>> sample = ItemLabelCache.Sample(query, 25);

            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append("```\n");
            foreach (KeyValuePair<string, string> kv in sample)
            {
                sb.Append(DiscordText.InCode(kv.Key).PadRight(28)).Append("  ").Append(DiscordText.InCode(kv.Value)).Append('\n');
            }
            sb.Append("```");
            eb.WithDescription(sb.ToString());
            if (!string.IsNullOrEmpty(query))
                eb.WithFooter($"Showing {sample.Count} matches for `{DiscordText.InCode(query)}`");
            else
                eb.WithFooter($"Showing first {sample.Count} alphabetically - `!kmh-items <query>` to filter");

            await raw.Channel.SendMessageAsync(embed: eb.Build()).ConfigureAwait(false);
        }

        // Discord shows <t:unix:R> in each reader's own clock; null when the ticks are not a time it can show.
        private static string Relative(long utcTicks)
        {
            if (utcTicks <= 0) return null;
            try { return $"<t:{((DateTimeOffset)new DateTime(utcTicks, DateTimeKind.Utc)).ToUnixTimeSeconds()}:R>"; }
            catch (ArgumentOutOfRangeException) { return null; }
        }

        private static string TryFormatRelative(long utcTicks) => Relative(utcTicks) ?? "(?)";

        private static string FormatExpiry(long utcTicks)
            => utcTicks <= 0 ? "never expires" : Relative(utcTicks) is string r ? "expires " + r : "expires (unknown)";
    }
}
