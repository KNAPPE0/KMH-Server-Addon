using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Features.Seasons
{
    internal static class SeasonHandler
    {
        public static void Register()
            => KmhRouter.RegisterHandler(KmhProtocol.Kind.SeasonArchiveRequest, OnRequest);

        private static void OnRequest(ServerClient client, KmhEnvelope env)
        {
            if (client == null) return;
            KmhRouter.SendTo(client, KmhProtocol.Kind.SeasonArchive, SeasonStore.BuildSnapshot());
        }

        public static void Broadcast()
        {
            Dto.SeasonArchiveSnapshot snap = SeasonStore.BuildSnapshot();
            KmhRouter.BroadcastToVerified(KmhProtocol.Kind.SeasonArchive, _ => snap);
        }
    }
}
