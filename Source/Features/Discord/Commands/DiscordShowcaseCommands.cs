using System.Collections.Generic;
using System.Threading.Tasks;
using KMHServerAddon.Features.LinkedAccounts;
using KMHServerAddon.Features.Marketplace;
using KMHServerAddon.Features.Marketplace.Dto;

namespace KMHServerAddon.Features.Discord
{
    internal static class DiscordShowcaseCommands
    {
        public static async Task<bool> TryHandleAsync(KmhDiscordMessage raw, string cmd, string[] parts)
        {
            switch (cmd)
            {
                case "kmh-showcase":
                case "kmh-shopfront":
                case "kmh-myshop":
                    await HandleShowcase(raw, parts).ConfigureAwait(false);
                    return true;
                default:
                    return false;
            }
        }

        private static async Task HandleShowcase(KmhDiscordMessage raw, string[] parts)
        {
            await DiscordIdentity.ConfirmAsync(raw?.Author?.Id ?? 0, DiscordIdentity.Act).ConfigureAwait(false);
            string caller = DiscordCommandUtil.ActiveLinkedUser(raw, DiscordIdentity.Act, "to publish a showcase", out string refusal);
            if (caller == null)
            {
                await raw.Channel.SendMessageAsync(refusal).ConfigureAwait(false);
                return;
            }

            ulong showcaseChannel = DiscordBridge.Config?.ShowcaseChannelId ?? 0;
            if (showcaseChannel == 0)
            {
                await raw.Channel.SendMessageAsync(
                    "Showcase channel is not configured. Ask an admin to set " +
                    "`Channels.Marketplace` in `Config/Discord/DiscordConfig.json`.")
                    .ConfigureAwait(false);
                return;
            }

            switch (parts.Length >= 2 ? parts[1].ToLowerInvariant() : "")
            {
                case "delete":
                case "remove":
                case "clear":
                    await DiscordBoardCommands.DeleteAsync(raw, caller, DiscordBoard.Showcase, "showcase").ConfigureAwait(false);
                    return;
                case "tagline":
                    await DiscordBoardCommands.TaglineAsync(raw, caller, DiscordBoard.Showcase, parts, "!kmh-showcase").ConfigureAwait(false);
                    return;
                case "":
                case "update":
                case "refresh":
                    // The public view: a showcase is posted where the whole server reads it, so guild-only listings stay out.
                    List<MarketplaceListing> mine = DiscordShowcaseBuilder.ListingsBy(MarketplaceStore.BuildSnapshot("")?.Listings, caller);
                    DiscordUserState.GetBoard(caller, DiscordBoard.Showcase, out _, out _, out string tagline);
                    string text = DiscordCompactText.Render(DiscordShowcaseBuilder.Build(caller, tagline, mine));
                    await DiscordBoardCommands.PostAsync(raw, caller, DiscordBoard.Showcase, showcaseChannel, text, "showcase",
                        $"{mine.Count} listing{(mine.Count == 1 ? "" : "s")}").ConfigureAwait(false);
                    return;
                default:
                    await raw.Channel.SendMessageAsync(
                        "Usage: `!kmh-showcase` (post/refresh) · `!kmh-showcase delete` · " +
                        "`!kmh-showcase tagline <text|clear>`")
                        .ConfigureAwait(false);
                    return;
            }
        }
    }
}
