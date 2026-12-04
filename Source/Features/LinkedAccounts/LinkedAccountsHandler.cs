using KMHServerAddon.Diagnostics;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Features.LinkedAccounts
{
    // Link and unlink are deliberately not wire-driven - only the Discord bridge and admin commands mutate the store.
    // The one wire answer is consent to a link a verified ticket already proved, and only for the Discord it named.
    internal static class LinkedAccountsHandler
    {
        public static void Register()
        {
            KmhRouter.RegisterHandler(KmhProtocol.Kind.LinkedAccountsRequest, OnRequest);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.LinkRequest,           OnLinkRequest);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.DiscordGlobalConsent,  DiscordIdentity.OnConsent);
        }

        private static void OnRequest(ServerClient client, KmhEnvelope env)
        {
            SendSnapshotTo(client);
        }

        private static void OnLinkRequest(ServerClient client, KmhEnvelope env)
        {
            string username = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(username)) return;
            if (Discord.DiscordBridge.Config?.IsEnabled != true)
            {
                KmhRouter.Notify(client, "negative", "Discord linking isn't set up on this server.");
                return;
            }
            if (!DiscordIdentity.LegacyAllowed)
            {
                KmhRouter.Notify(client, "negative", LegacyOffNotice);
                return;
            }
            string code = Discord.DiscordLinkFlow.IssueCodeFor(username);
            int    mins = (int)Discord.DiscordLinkFlow.TimeToLive.TotalMinutes;
            KmhRouter.SendTo(client, KmhProtocol.Kind.LinkCode, new { code = code, ttl_minutes = mins });
        }

        internal const string LegacyOffNotice =
            "This server no longer links Discord with codes. Connect Discord on the Account page; the server asks once when you join.";

        public static void SendSnapshotTo(ServerClient client)
        {
            if (client == null) return;
            Dto.LinkedAccountsSnapshot snapshot = LinkedAccountsStore.WithOwnGlobalLink(LinkedAccountsStore.BuildSnapshot(), client.GetData<UserFile>()?.Username);
            KmhRouter.SendTo(client, KmhProtocol.Kind.LinkedAccountsSnapshot, snapshot);
        }

        public static void BroadcastSnapshot()
        {
            Dto.LinkedAccountsSnapshot snapshot = LinkedAccountsStore.BuildSnapshot();
            KmhRouter.BroadcastToVerified(KmhProtocol.Kind.LinkedAccountsSnapshot, u => LinkedAccountsStore.WithOwnGlobalLink(snapshot, u));
            ServerLog.Verbose($"LinkedAccounts: broadcast snapshot ({snapshot.Links.Count} links) to all verified clients");
        }
    }
}
