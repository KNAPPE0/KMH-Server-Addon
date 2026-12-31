namespace KMHServerAddon.SubProtocol
{
    // What a CLIENT declares, sent in the hello ack. Not KmhCapabilities: the contract asserts those are advertised.
    internal static class KmhClientCapabilities
    {
        // The client stores queued notices and acknowledges them, so the server can hold them until it hears back.
        public const string DurableNotifications = "durable_notifications";

        // The client requests its own snapshots when its session starts, so the join push would only repeat them.
        public const string SelfHydrates = "self_hydrates";

        // The client reads RWT packets past RWT's 16 MiB cap, so a save that large can still go back to it.
        public const string LargePackets = "large_packets";

        // The client holds, places or returns each RWT gift and says which, so an unconfirmed one can be offered again.
        public const string RwtTransfers = "rwt_transfers";
        public const string RwtMarket = "rwt_market";

        // The client waits for the server to hand over an accepted counter-offer; without it a trade cannot be all-or-nothing.
        public const string TradeDelivery = "trade_delivery";
    }
}
