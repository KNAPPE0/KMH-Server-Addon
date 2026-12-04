using System;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.SubProtocol;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Features.Global
{
    // A network ban is enforced here because this is the first moment the account is known.
    internal static class KmhJoinTicketHandler
    {
        public static void Register() => KmhRouter.RegisterHandler(KmhProtocol.Kind.JoinTicket, OnTicket);

        // A server cannot opt out of a ban on its own behalf: it is simply never sent the list.

        private static void OnTicket(ServerClient client, KmhEnvelope env)
            => Handle(client, env?.Data?["ticket"] as JObject, env?.GetString("unverified", "") ?? "",
                      GlobalConfig.Current.RegisteredServerId ?? "", DateTimeOffset.UtcNow);

        internal static void Handle(ServerClient client, JObject raw, string declared, string myId, DateTimeOffset now)
        {
            // A declared no-ticket reason is kept for wording, never answered as a failed ticket.
            if (raw == null && declared.Length > 0)
            {
                KmhVerifiedPlayers.NoteUnverified(client, declared);
                return;
            }
            KmhJoinTicket ticket = KmhJoinTicket.Parse(raw);

            TicketResult result = KmhJoinTicketVerifier.Verify(ticket, myId, now, KmhVerifiedPlayers.SessionNonceIfSent(client));
            if (result != TicketResult.Ok)
            {
                // Unverified is not refused: refusing everyone whenever Global is unreachable is worse.
                ServerLog.Verbose($"Global: join ticket not accepted for '{Name(client)}' - {KmhJoinTicketVerifier.Describe(result)}.");
                KmhVerifiedPlayers.NoteUnverified(client, KmhVerifiedPlayers.TicketRefused);
                Reply(client, false, KmhJoinTicketVerifier.Describe(result));
                return;
            }

            // Learned before the ban check so a banned player who returns without a ticket is still known.
            KmhKnownIdentities.Learn(Name(client), ticket.PlayerGlobalId, now.ToUnixTimeSeconds());

            Moderation.BanEntry local = Moderation.BanStore.Find("", ticket.PlayerGlobalId, "", now.ToUnixTimeSeconds());
            if (local != null)
            {
                ServerLog.Warn($"Ban: refused '{Name(client)}' - verified as an account banned here under another name.");
                Reply(client, false, "You are banned from this server.");
                client.Listener?.MarkForDisconnect();
                return;
            }

            NetworkBanEntry ban = KmhNetworkBans.Find(ticket.PlayerGlobalId, now.ToUnixTimeSeconds());
            if (ban != null)
            {
                ServerLog.Warn($"Global: refused '{Name(client)}' - banned from official servers"
                             + (string.IsNullOrEmpty(ban.Reason) ? "." : $" ({ban.Reason})."));
                Reply(client, false, string.IsNullOrEmpty(ban.Reason)
                    ? "You are banned from official Colony Nexus servers."
                    : "You are banned from official Colony Nexus servers: " + ban.Reason);
                client.Listener?.MarkForDisconnect();
                return;
            }

            KmhVerifiedPlayers.Record(client, ticket.PlayerGlobalId, ticket.Username);
            ServerLog.Verbose($"Global: '{Name(client)}' verified as {ticket.PlayerGlobalId}.");
            Reply(client, true, "");
            Federation.FederationService.OnVerifiedJoin(Name(client), ticket.PlayerGlobalId);
            // The RWT session's own account, never the ticket's name: the ticket says who plays it, not which account.
            LinkedAccounts.DiscordIdentity.OnVerifiedTicket(client, client?.GetData<UserFile>()?.Username, ticket, now.ToUnixTimeSeconds());
        }

        private static void Reply(ServerClient client, bool ok, string reason)
            => KmhRouter.SendTo(client, KmhProtocol.Kind.JoinVerified, new { ok, reason });

        private static string Name(ServerClient client)
            => client?.GetData<UserFile>()?.Username ?? "(unknown)";
    }
}
