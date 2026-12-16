using KMHServerAddon.Diagnostics;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Features.Marketplace
{
    internal static class MarketplaceHandler
    {
        public static void Register()
        {
            KmhRouter.RegisterHandler(KmhProtocol.Kind.MarketplaceRequest, OnRequest);
            KmhRouter.RegisterHandler(KmhProtocol.Kind.MarketplaceBuy,     Util.KmhTradeThrottle.Wrap("market", OnBuy));
            KmhRouter.RegisterHandler(KmhProtocol.Kind.MarketplaceCancel,  Util.KmhTradeThrottle.Wrap("market", OnCancel));
            KmhRouter.RegisterHandler(KmhProtocol.Kind.MarketplacePost,    Util.KmhTradeThrottle.Wrap("market", OnPost));
        }

        private static void OnRequest(ServerClient client, KmhEnvelope env)
        {
            SendSnapshotTo(client);
        }

        private static void OnPost(ServerClient client, KmhEnvelope env)
        {
            string username       = client?.GetData<UserFile>()?.Username;
            string itemDefName    = env?.GetString("item_def_name") ?? "";
            string stuffDefName   = env?.GetString("stuff_def_name") ?? "";
            int    qualityIndex   = env?.GetInt("quality_index", 0) ?? 0;
            int    qty            = env?.GetInt("qty", 0) ?? 0;
            int    price          = env?.GetInt("unit_price_silver", 0) ?? 0;
            int    priceMilli     = env?.GetInt("unit_price_milli", -1) ?? -1;   // -1 is an old client: derive from whole silver
            string visibility     = env?.GetString("visibility", "public") ?? "public";
            int    expiresInHours = env?.GetInt("expires_hours", 0) ?? 0;
            string fingerprint    = env?.GetString("fingerprint") ?? "";

            var op = new Security.KmhOpClaim("mkt.post", username, env);
            if (!op.Begin()) { SendSnapshotTo(client); SendTreasurySnapshotTo(client); return; }

            long id;
            string reason;
            // A fingerprint means the item is escrowed from the payload store with its state intact.
            if (!string.IsNullOrEmpty(fingerprint))
                id = MarketplaceStore.PostPayload(username, fingerprint, qty, price, visibility, expiresInHours, out reason, priceMilli);
            else
                id = MarketplaceStore.Post(username, itemDefName, qty, price, visibility, expiresInHours, out reason,
                                            stuffDefName, qualityIndex, priceMilli);
            if (id == 0)
            {
                op.Release();
                ServerLog.Verbose($"Marketplace post rejected for {username}: {reason}");
                KmhRouter.Notify(client, "negative",
                    string.IsNullOrEmpty(reason) ? "Listing failed - check the item, quantity, and price." : reason);
                // The optimistic UI already showed the items as gone, so a failed post has to be corrected.
                SendTreasurySnapshotTo(client);
                return;
            }
            ServerLog.Info($"Marketplace: {username} posted listing #{id} ({qty}x {itemDefName} @ {price}s)");
            KmhRouter.Notify(client, "positive", "Listing posted.");
            BroadcastSnapshot();
            SendTreasurySnapshotTo(client);
        }

        internal static MarketplaceStore.PurchaseQuote? QuoteFrom(KmhEnvelope env)
            => env?.GetBool("exact_qty") == true
                ? new MarketplaceStore.PurchaseQuote(env.GetLong("expected_price_milli", -1),
                    env.GetString("expected_def"), env.GetString("expected_fingerprint"), env.GetLong("expected_listed_ticks", -1))
                : null;

        private static void OnBuy(ServerClient client, KmhEnvelope env)
        {
            string username  = client?.GetData<UserFile>()?.Username;
            long   listingId = env?.GetLong("listing_id", 0) ?? 0;
            int    qty       = env?.GetInt("qty", 0) ?? 0;

            if (listingId <= 0 || qty <= 0) return;

            var op = new Security.KmhOpClaim("mkt.buy", username, env);
            if (!op.Begin()) { SendSnapshotTo(client); SendTreasurySnapshotTo(client); return; }

            if (MarketplaceStore.Buy(username, listingId, qty, out string sellerUsername, out int boughtQty, out int paidSilver,
                                     env?.OpId ?? "", QuoteFrom(env)))
            {
                ServerLog.Info($"Marketplace: {username} bought x{boughtQty} of listing #{listingId} for {paidSilver}s");
                // The client only said "request sent", and every other value move answers its actor.
                KmhRouter.Notify(client, "positive", $"Bought x{boughtQty} for {Util.SilverFmt.Format(paidSilver)}. Delivery goes to your treasury.");
                SendTreasurySnapshotTo(client);
                AfterSale(username, sellerUsername);
            }
            else
            {
                op.Release();
                ServerLog.Verbose($"Marketplace buy rejected for {username} (listing #{listingId} qty {qty})");
                KmhRouter.Notify(client, "negative", "Purchase failed - not enough silver, or the listing changed.");
                // The optimistic UI already applied the purchase, so a rejection has to be corrected.
                SendSnapshotTo(client);
                SendTreasurySnapshotTo(client);
            }
        }

        private static void OnCancel(ServerClient client, KmhEnvelope env)
        {
            string username  = client?.GetData<UserFile>()?.Username;
            long   listingId = env?.GetLong("listing_id", 0) ?? 0;
            if (listingId <= 0) return;

            if (MarketplaceStore.Cancel(username, listingId))
            {
                ServerLog.Info($"Marketplace: {username} cancelled listing #{listingId}");
                BroadcastSnapshot();
                SendTreasurySnapshotTo(client);
            }
            else
            {
                ServerLog.Verbose($"Marketplace cancel rejected for {username} (listing #{listingId} not found or not seller)");
                KmhRouter.Notify(client, "negative", "Couldn't cancel that listing - it may be gone or not yours.");
            }
        }

        private static void SendSnapshotTo(ServerClient client)
        {
            string username = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(username)) return;
            KmhRouter.SharedReply kept = KeptReply(username, System.DateTime.UtcNow.Ticks);
            if (kept != null) { kept.SendTo(client); return; }
            Dto.MarketplaceSnapshot snapshot = MarketplaceStore.BuildSnapshot(username);
            KmhRouter.SendTo(client, KmhProtocol.Kind.MarketplaceSnapshot, snapshot);
        }

        // An open window asks every 12 s; between changes, viewers who see the same listings share one encoded frame.
        internal static readonly System.TimeSpan KeptFor = System.TimeSpan.FromSeconds(30);
        // Each kept frame holds the whole board, so only this many guilds' frames are held at once.
        internal static int MaxKept = 16;
        internal static int KeptCount { get { lock (_kept) return _kept.Count; } }
        private sealed class Kept { public KmhRouter.SharedReply Reply; public long Generation, AtTicks; public string Reach; }
        private static readonly System.Collections.Generic.Dictionary<string, Kept> _kept
            = new System.Collections.Generic.Dictionary<string, Kept>(System.StringComparer.Ordinal);

        // Null where only a build of its own is safe: a seller of non-public listings, a visibility hook, no caller.
        internal static KmhRouter.SharedReply KeptReply(string username, long nowTicks)
        {
            System.Collections.Generic.HashSet<string> sellers = MarketplaceStore.SellersWithGuildOnlyListings();
            string key = MarketplaceStore.ShareKeyFor(username, sellers);
            if (key == null) return null;
            long generation = MarketplaceStore.Generation;
            // Who sees a guild-only post moves with guilds and alliances, which no marketplace save records.
            string reach = Guilds.GuildStore.ReachOf(username, sellers).Fingerprint()
                         + "\u0003" + Economy.EconomyConfig.Current.Marketplace.TaxPercent;
            lock (_kept)
            {
                if (_kept.TryGetValue(key, out Kept k) && k.Generation == generation && k.Reach == reach
                    && nowTicks >= k.AtTicks && nowTicks - k.AtTicks < KeptFor.Ticks)
                    return k.Reply;
            }
            var made = new KmhRouter.SharedReply(KmhProtocol.Kind.MarketplaceSnapshot, MarketplaceStore.BuildSnapshot(username));
            // A change during the build makes this frame one that no later lookup would accept, so it is not kept.
            if (MarketplaceStore.Generation != generation) return made;
            lock (_kept)
            {
                string oldest = null;
                foreach (string held in new System.Collections.Generic.List<string>(_kept.Keys))
                {
                    Kept h = _kept[held];
                    if (h.Generation < generation || nowTicks < h.AtTicks || nowTicks - h.AtTicks >= KeptFor.Ticks) _kept.Remove(held);
                    else if (held != key && (oldest == null || h.AtTicks < _kept[oldest].AtTicks)) oldest = held;
                }
                if (_kept.TryGetValue(key, out Kept newer) && newer.Generation > generation) return made;
                if (!_kept.ContainsKey(key) && _kept.Count >= System.Math.Max(1, MaxKept) && oldest != null) _kept.Remove(oldest);
                _kept[key] = new Kept { Reply = made, Generation = generation, AtTicks = nowTicks, Reach = reach };
            }
            return made;
        }

        // The seller set is derived once here, not per recipient, or every viewer costs another full snapshot build.
        internal static void BroadcastSnapshot()
        {
            MarketplaceStore.NoteChanged();
            Maintenance.KmhInvalidation.MarketplaceAnnounced();
            System.Collections.Generic.HashSet<string> guildOnlySellers = MarketplaceStore.SellersWithGuildOnlyListings();
            KmhRouter.BroadcastToInterested(KmhProtocol.Kind.MarketplaceSnapshot,
                u => MarketplaceStore.ShareKeyFor(u, guildOnlySellers),
                u => MarketplaceStore.BuildSnapshot(u));
        }

        private static void SendTreasurySnapshotTo(ServerClient client) => Treasury.TreasuryHandler.SendSnapshotTo(client);

        internal static void PushTreasuryTo(string username) => Treasury.TreasuryHandler.PushTo(username);

        // A sale reaches the same consequences whoever asked for it (a player or an extension): every board, the seller's vault, the seller told.
        internal static void AfterSale(string buyer, string seller)
        {
            BroadcastSnapshot();
            PushTreasuryTo(seller);
            if (!string.Equals(seller, buyer, System.StringComparison.OrdinalIgnoreCase))
                Features.Notifications.KmhNotify.ToUser(seller, "positive", "Marketplace sale",
                    "One of your marketplace listings sold - the silver is in your treasury.");
        }
    }
}
