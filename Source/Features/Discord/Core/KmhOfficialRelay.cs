namespace KMHServerAddon.Features.Discord
{
    // Colony Nexus Global bridges Global Chat to this channel itself. A game server posting its own chat there is fine;
    // taking lines from it or bridging Global Chat there too would deliver each line twice and loop Global's own posts.
    internal static class KmhOfficialRelay
    {
        internal const ulong ChannelId = 1508410468841160875UL;

        internal static bool Is(ulong channel) => channel == ChannelId;
    }
}
