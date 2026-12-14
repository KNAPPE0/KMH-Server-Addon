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

        // While Global itself is out, a player this server saw verified recently may still play; never counted as verified.
        internal const long OutageBindingSeconds = 48 * 3600;

        private static void OnTicket(ServerClient client, KmhEnvelope env)
            => Handle(client, env?.Data?["ticket"] as JObject, env?.GetString("unverified", "") ?? "",
                      GlobalConfig.Current.RegisteredServerId ?? "", DateTimeOffset.UtcNow, resume: env?.GetString("resume", "") ?? "",
                      resumeHeld: env?.GetString("resume_held", null));

        // globalOut is this server's own link to Global, read live unless a test names it.
        internal static void Handle(ServerClient client, JObject raw, string declared, string myId, DateTimeOffset now, bool? globalOut = null,
                                    string resume = "", string resumeHeld = null)
        {
            bool outage = globalOut ?? KmhGlobalRegistrar.State == GlobalLinkState.Unreachable;
            // A declared no-ticket reason is kept for wording, never answered as a failed ticket.
            if (raw == null && declared.Length > 0)
            {
                KmhVerifiedPlayers.NoteUnverified(client, declared);
                Unproven(client, KmhVerifiedPlayers.UnverifiedWhy(client), myId, now, outage, resume);
                return;
            }
            KmhJoinTicket ticket = KmhJoinTicket.Parse(raw);

            TicketResult result = KmhJoinTicketVerifier.Verify(ticket, myId, now, KmhVerifiedPlayers.SessionNonceIfSent(client),
                                                               reached => ReachedIsMine(client, reached));
            if (result != TicketResult.Ok)
            {
                ServerLog.Verbose($"Global: join ticket not accepted for '{Name(client)}' - {KmhJoinTicketVerifier.Describe(result)}.");
                if (result == TicketResult.WrongAddress)
                    ServerLog.Info($"Global: '{Name(client)}' connected through {ticket.Reached}, which is neither this server's own address "
                                 + "nor in JoinAddresses (KMH-Data/Config/Global.json). If that is your tunnel or forwarded port, list it there; "
                                 + "if it is not yours, another server relayed this player's sign-in and was refused.");
                KmhVerifiedPlayers.NoteUnverified(client, KmhVerifiedPlayers.TicketRefused);
                if (Enforcement.EnforcementAdmission.AwaitingIdentity(client))
                    Enforcement.EnforcementAdmission.RefuseIdentity(client, myId.Length == 0 ? NotRegistered
                        : result == TicketResult.WrongAddress ? AddressUnmatched
                        : "Colony Nexus could not confirm your sign-in: " + KmhJoinTicketVerifier.Describe(result));
                else Reply(client, false, result == TicketResult.WrongAddress ? AddressUnmatched : KmhJoinTicketVerifier.Describe(result));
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

            // A fresh ticket mid-session, sent after a Discord link, keeps the play this session has already shown.
            bool again = KmhVerifiedPlayers.IdFor(client) == ticket.PlayerGlobalId;
            // One player, one session: the newer connection is the one a reconnecting player is sitting at.
            ServerClient older = KmhVerifiedPlayers.Record(client, ticket.PlayerGlobalId, ticket.Username, ticket.Nonce);
            if (older != null)
            {
                ServerLog.Info($"Global: '{Name(older)}' signed in again from another session - the older one is closed.");
                older.Listener?.MarkForDisconnect();
            }
            ServerLog.Verbose($"Global: '{Name(client)}' verified as {ticket.PlayerGlobalId}.");
            if (ticket.Version == KmhJoinTicket.Version3 && !ticket.ReachChecked)
                ServerLog.Info($"Global: '{Name(client)}' signed in through an address Global does not know; it is this server's own, so the sign-in counts.");
            if (!again) PlayerStats.KmhGameplayEvidence.Begin(client, now.UtcTicks, StoredClock(client));
            Reply(client, true, "", KmhKnownIdentities.IssueResumeKey(Name(client), now.ToUnixTimeSeconds(),
                                                                     resumeHeld != null && resumeHeld.Length <= 128 ? resumeHeld : null));
            Enforcement.EnforcementAdmission.IdentityProven(client);
            Federation.FederationService.OnVerifiedJoin(Name(client), ticket.PlayerGlobalId);
            // The RWT session's own account, never the ticket's name: the ticket says who plays it, not which account.
            LinkedAccounts.DiscordIdentity.OnVerifiedTicket(client, client?.GetData<UserFile>()?.Username, ticket, now.ToUnixTimeSeconds());
        }

        internal const string NotRegistered = "this server is not registered with Colony Nexus Global, so it cannot confirm anyone's sign-in";
        internal const string AddressUnmatched = "Colony Nexus could not match the address you connected through to this server; ask its owner which address to use";
        internal const string AddressListed = "connect through the address this server lists, {0}";

        // Tests name the answer; a live server asks its own interfaces and the owner's JoinAddresses.
        internal static Func<ServerClient, string, bool> ReachedIsMineHook;

        private static bool ReachedIsMine(ServerClient client, string reached)
            => ReachedIsMineHook?.Invoke(client, reached)
               ?? KmhReachedAddress.IsMine(reached, RwtCompat.RemoteAddressOf(client), Master.ServerConfig?.Port ?? 0,
                                           GlobalConfig.Current.JoinAddresses);

        // A listed server names its address; one that keeps it private sends the player to its owner, never to the browser.
        internal static string OtherAddressText(string publicHost, string endpoint)
            => string.IsNullOrWhiteSpace(publicHost) ? AddressUnmatched : AddressListed.Replace("{0}", endpoint);

        // No ticket: refused, unless the server's own view backs the reason, this account was verified here recently, and
        // its game holds the key this server gave it then: an RWT login alone is replayable by any server it was sent to.
        private static void Unproven(ServerClient client, string why, string myId, DateTimeOffset now, bool globalOut, string resume)
        {
            if (!Enforcement.EnforcementAdmission.AwaitingIdentity(client)) return;
            bool registered = (myId ?? "").Length > 0;
            if (registered && MayUseBinding(why, globalOut, RwtCompat.RemoteAddressOf(client))
                && KmhKnownIdentities.VerifiedWithin(Name(client), now.ToUnixTimeSeconds(), OutageBindingSeconds)
                && KmhKnownIdentities.ResumeMatches(Name(client), resume))
            {
                ServerLog.Info($"Global: '{Name(client)}' admitted on a sign-in verified here recently ({why}); not counted as verified.");
                Enforcement.EnforcementAdmission.IdentityProven(client);
                return;
            }
            Enforcement.EnforcementAdmission.RefuseIdentity(client, !registered ? NotRegistered
                : why == KmhVerifiedPlayers.SignedOut ? "sign in to Colony Nexus with Steam to play on this server"
                : why == KmhVerifiedPlayers.OtherAddress ? OtherAddressText(GlobalConfig.Current.PublicHost, GlobalStatusProbe.Endpoint())
                : "Colony Nexus could not confirm your sign-in (" + why + ")");
        }

        // The client's reason is a claim: a local address must be the socket's own, an outage this server's own link.
        internal static bool MayUseBinding(string why, bool globalOut, System.Net.IPAddress remote)
            => why == KmhVerifiedPlayers.LocalAddress ? IsLocal(remote)
             : why == KmhVerifiedPlayers.Unconfirmed && globalOut;

        internal static bool IsLocal(System.Net.IPAddress ip)
            => ip != null && (System.Net.IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal
                              || GlobalConfigCheck.IsPrivateHost(ip.ToString()));

        // The save RWT hands this player's game at login, which its clocks continue from: read once, head only.
        private static PlayerStats.KmhGameplayEvidence.SaveClock? StoredClock(ServerClient client)
        {
#if RWT_RT
            return PlayerStats.KmhGameplayEvidence.ReadClock(SubProtocol.Patches.Patch_PM_Transfers_Journal.SavePath(client));
#else
            return null;
#endif
        }

        private static void Reply(ServerClient client, bool ok, string reason, string resume = null)
            => KmhRouter.SendTo(client, KmhProtocol.Kind.JoinVerified, resume == null ? (object)new { ok, reason } : new { ok, reason, resume });

        private static string Name(ServerClient client)
            => client?.GetData<UserFile>()?.Username ?? "(unknown)";
    }
}
