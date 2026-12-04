using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Kmh.Discord.Wire;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Features.ItemLabels;
using KMHServerAddon.Features.LinkedAccounts;

namespace KMHServerAddon.Features.Discord
{
    internal static class DiscordWtbCommands
    {
        // A full board still fits one message.
        private const int MaxEntriesPerUser = 25;

        private const int MaxQty            = 10_000;
        private const int MaxUnitPrice      = 1_000_000;

        public static async Task<bool> TryHandleAsync(KmhDiscordMessage raw, string cmd, string[] parts)
        {
            switch (cmd)
            {
                case "kmh-wtb":
                case "kmh-want":
                case "kmh-wanted":
                    await HandleWtb(raw, parts).ConfigureAwait(false);
                    return true;
                default:
                    return false;
            }
        }

        private static async Task HandleWtb(KmhDiscordMessage raw, string[] parts)
        {
            await DiscordIdentity.ConfirmAsync(raw?.Author?.Id ?? 0, DiscordIdentity.Act).ConfigureAwait(false);
            string caller = DiscordCommandUtil.ActiveLinkedUser(raw, DiscordIdentity.Act, "to use the WTB board", out string refusal);
            if (caller == null)
            {
                await raw.Channel.SendMessageAsync(refusal).ConfigureAwait(false);
                return;
            }

            ulong channel = DiscordBridge.Config?.EffectiveWtbChannelId ?? 0;

            switch (parts.Length >= 2 ? parts[1].ToLowerInvariant() : "")
            {
                case "add":
                    await HandleAdd(raw, caller, parts).ConfigureAwait(false);
                    return;
                case "remove":
                case "rm":
                case "del":
                    await HandleRemove(raw, caller, parts).ConfigureAwait(false);
                    return;
                case "list":
                case "mine":
                case "show":
                    await HandleList(raw, caller).ConfigureAwait(false);
                    return;
                case "clear":
                case "wipe":
                    await HandleClear(raw, caller).ConfigureAwait(false);
                    return;
                case "delete":
                    await DiscordBoardCommands.DeleteAsync(raw, caller, DiscordBoard.Wtb, "WTB board").ConfigureAwait(false);
                    return;
                case "tagline":
                    await DiscordBoardCommands.TaglineAsync(raw, caller, DiscordBoard.Wtb, parts, "!kmh-wtb").ConfigureAwait(false);
                    return;
                case "":
                case "update":
                case "refresh":
                    if (channel == 0)
                    {
                        await raw.Channel.SendMessageAsync(
                            "No WTB channel configured. Ask an admin to set " +
                            "`Channels.Marketplace` in Config/Discord/DiscordConfig.json.")
                            .ConfigureAwait(false);
                        return;
                    }
                    List<DiscordUserState.WtbEntry> entries = DiscordUserState.WtbEntries(caller);
                    DiscordUserState.GetBoard(caller, DiscordBoard.Wtb, out _, out _, out string tagline);
                    await DiscordBoardCommands.PostAsync(raw, caller, DiscordBoard.Wtb, channel,
                        DiscordCompactText.Render(DiscordWtbBuilder.Build(caller, tagline, entries)), "WTB board",
                        $"{entries.Count} entr{(entries.Count == 1 ? "y" : "ies")}").ConfigureAwait(false);
                    return;
                default:
                    await raw.Channel.SendMessageAsync(
                        "Usage: `!kmh-wtb add <item> <qty> <max-price>` · `!kmh-wtb remove <item>` · " +
                        "`!kmh-wtb list` · `!kmh-wtb clear` · `!kmh-wtb` (post/refresh) · " +
                        "`!kmh-wtb delete` · `!kmh-wtb tagline <text|clear>`")
                        .ConfigureAwait(false);
                    return;
            }
        }

        // The indexes below follow the shape: !kmh-wtb add <item words...> <qty> <price>
        private static async Task HandleAdd(KmhDiscordMessage raw, string caller, string[] parts)
        {
            if (parts.Length < 5
             || !int.TryParse(parts[parts.Length - 2], out int qty)   || qty   <= 0
             || !int.TryParse(parts[parts.Length - 1], out int price) || price <= 0)
            {
                await raw.Channel.SendMessageAsync(
                    "Usage: `!kmh-wtb add <item> <max-qty> <max-unit-price>`\n" +
                    "Examples:\n" +
                    "  `!kmh-wtb add plasteel 100 10`\n" +
                    "  `!kmh-wtb add \"power armor\" 1 800`")
                    .ConfigureAwait(false);
                return;
            }
            if (qty   > MaxQty)       qty   = MaxQty;
            if (price > MaxUnitPrice) price = MaxUnitPrice;

            string itemRaw = DiscordCommandUtil.ItemWords(parts, 2, parts.Length - 2);

            string defName = ItemLabelCache.ResolveDefNameByQuery(itemRaw, out List<string> candidates);
            if (defName == null)
            {
                if (candidates != null && candidates.Count > 1)
                {
                    await raw.Channel.SendMessageAsync(DiscordCommandUtil.AmbiguousItems(itemRaw, candidates)).ConfigureAwait(false);
                    return;
                }
                string fallback = itemRaw.Replace(' ', '_');
                defName = fallback.Length > 64 ? fallback.Substring(0, 64) : fallback;
            }

            bool ok = DiscordUserState.AddOrUpdateWtb(caller, defName, qty, price, MaxEntriesPerUser);
            if (!ok)
            {
                await raw.Channel.SendMessageAsync(
                    $"WTB list is full ({MaxEntriesPerUser} entries max). Use `!kmh-wtb remove <item>` first.")
                    .ConfigureAwait(false);
                return;
            }
            string label = ItemLabelCache.LabelFor(defName);
            await raw.Channel.SendMessageAsync(
                $"Added WTB: **{qty:N0}× {DiscordText.Escape(label)}** @ `≤{price:N0}s`/ea. Run `!kmh-wtb` to refresh your board.")
                .ConfigureAwait(false);
        }

        private static async Task HandleRemove(KmhDiscordMessage raw, string caller, string[] parts)
        {
            if (parts.Length < 3)
            {
                await raw.Channel.SendMessageAsync("Usage: `!kmh-wtb remove <item>`").ConfigureAwait(false);
                return;
            }
            // Read as add reads it, quotes dropped, or a quoted name added cannot be removed by the same words.
            string itemRaw = DiscordCommandUtil.ItemWords(parts, 2, parts.Length);
            string defName = ItemLabelCache.ResolveDefNameByQuery(itemRaw, out _);
            if (defName == null) defName = itemRaw.Replace(' ', '_');

            int removed = DiscordUserState.RemoveWtb(caller, defName);
            await raw.Channel.SendMessageAsync(
                removed == 0
                    ? $"No WTB entry for **{DiscordText.Escape(ItemLabelCache.LabelFor(defName))}** found."
                    : $"Removed WTB for **{DiscordText.Escape(ItemLabelCache.LabelFor(defName))}**. Run `!kmh-wtb` to refresh.")
                .ConfigureAwait(false);
        }

        private static async Task HandleList(KmhDiscordMessage raw, string caller)
        {
            DiscordUserState.GetBoard(caller, DiscordBoard.Wtb, out _, out _, out string tagline);
            await raw.Channel.SendMessageAsync(DiscordCompactText.Render(DiscordWtbBuilder.Build(caller, tagline, DiscordUserState.WtbEntries(caller))))
                .ConfigureAwait(false);
        }

        private static async Task HandleClear(KmhDiscordMessage raw, string caller)
        {
            int n = DiscordUserState.ClearWtb(caller);
            await raw.Channel.SendMessageAsync(
                n == 0
                    ? "Your WTB list was already empty."
                    : $"Cleared {n} WTB entr{(n == 1 ? "y" : "ies")}. Run `!kmh-wtb` to refresh your board.")
                .ConfigureAwait(false);
        }

    }
}
