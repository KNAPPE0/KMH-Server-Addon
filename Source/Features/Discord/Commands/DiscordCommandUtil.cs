using System.Collections.Generic;
using KMHServerAddon.Features.ItemLabels;
using KMHServerAddon.Features.LinkedAccounts;

namespace KMHServerAddon.Features.Discord
{
    internal static class DiscordCommandUtil
    {
        // Id only: a display-name fallback would let someone act as any player whose name they copy.
        internal static string LinkedUsername(KmhDiscordMessage raw, string use = DiscordIdentity.Display)
        {
            if (raw?.Author == null) return null;
            return DiscordIdentity.PlayerFor(raw.Author.Id, use);
        }

        // The one gate for acting as a player from Discord: linked by id, not banned, not frozen; else null and the reply.
        // Callers await DiscordIdentity.ConfirmAsync for their purpose first; without it a link not checked lately is refused.
        internal static string ActiveLinkedUser(ulong discordId, string use, string action, out string refusal)
        {
            string why = DiscordIdentity.Unlinked;
            string user = discordId == 0 ? null : DiscordIdentity.PlayerFor(discordId, use, out why);
            refusal = string.IsNullOrEmpty(user) ? NotLinkedRefusal(why, action)
                : Moderation.BanGate.IsBannedAccount(user) ? "Your Colony Nexus account is banned on this server."
                : DiscordIdentity.AnyLinkedAccountBanned(discordId) ? "This Discord account is linked to an account that is banned on this server. Ask an admin."
                : Moderation.KmhEconomyGuard.IsFrozen(user) ? Moderation.KmhEconomyGuard.FrozenRefusal
                : null;
            return refusal == null ? user : null;
        }

        internal static string ActiveLinkedUser(KmhDiscordMessage raw, string use, string action, out string refusal)
            => ActiveLinkedUser(raw?.Author?.Id ?? 0, use, action, out refusal);

        internal static string NotLinkedRefusal(string why, string action)
        {
            if (why == DiscordIdentity.Unconfirmed)
                return $"Colony Nexus Global could not confirm your Discord link just now, so nothing was done {action}. "
                     + "Try again in a few minutes, or join the server once to refresh it.";
            if (why == DiscordIdentity.Rejoin)
                return $"Your Discord link on this server needs a fresh sign-in, so nothing was done {action}. Join the server once, then try again.";
            if (why == DiscordIdentity.Suspended)
                return $"Your Discord link on this server is paused because Colony Nexus Global no longer confirms it here, so nothing was done {action}. "
                     + "Join the server and choose Use to resume it.";
            if (why == DiscordIdentity.Ambiguous)
                return "This Discord account is linked to more than one account on this server, so it cannot act as either. Ask an admin.";
            return DiscordIdentity.LegacyAllowed
                ? $"Link your Discord first {action}. In RimWorld: Account page -> Connect Discord, or `/kmh link` and then here `!kmh-link <code>`."
                : $"Link your Discord first {action}. In RimWorld: Account page -> Connect Discord, then join this server and accept.";
        }

        internal static string JoinFrom(string[] parts, int startIndex)
        {
            if (parts == null || startIndex >= parts.Length) return "";
            return JoinWords(parts, startIndex, parts.Length);
        }

        internal static string JoinWords(string[] parts, int start, int end)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = start; i < end; i++)
            {
                if (i > start) sb.Append(' ');
                sb.Append(parts[i]);
            }
            return sb.ToString();
        }

        // An item name between the command and its trailing numbers; quotes are optional and dropped.
        internal static string ItemWords(string[] parts, int start, int end)
            => JoinWords(parts, start, end).Replace('_', ' ').Replace("\"", "").Trim();

        internal static string AmbiguousItems(string query, List<string> candidates)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append("`").Append(DiscordText.InCode(query)).Append("` matches multiple items - be more specific:\n");
            foreach (string c in candidates)
            {
                sb.Append("• **").Append(DiscordText.Escape(ItemLabelCache.LabelFor(c)))
                  .Append("** _(").Append(c).Append(")_\n");
            }
            return sb.ToString();
        }
    }
}
