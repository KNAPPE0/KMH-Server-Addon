using System;
using System.Collections.Generic;
using KMH.Sdk.Server.Apis;
using KMH.Sdk.Server.Records;

namespace KMHServerAddon.Extensibility
{
    // Facades rather than the stores themselves, so the SDK contract never inherits their wire and on-disk concerns.

    internal sealed class TreasuryApiImpl : ITreasuryApi
    {
        public long GetSilver(string username) =>
            Features.Treasury.TreasuryStore.GetSnapshotFor(username)?.SilverBalance ?? 0;

        public IReadOnlyDictionary<string, int> GetItems(string username)
        {
            Features.Treasury.Dto.TreasurySnapshot snap =
                Features.Treasury.TreasuryStore.GetSnapshotFor(username);
            return snap?.Items != null
                ? new Dictionary<string, int>(snap.Items, StringComparer.OrdinalIgnoreCase)
                : (IReadOnlyDictionary<string, int>)new Dictionary<string, int>();
        }

        public IReadOnlyList<TreasuryTransactionRecord> GetRecentTransactions(string username)
        {
            Features.Treasury.Dto.TreasurySnapshot snap =
                Features.Treasury.TreasuryStore.GetSnapshotFor(username);
            List<TreasuryTransactionRecord> result = new List<TreasuryTransactionRecord>();
            if (snap?.RecentTransactions != null)
            {
                foreach (Features.Treasury.Dto.TreasuryTransaction tx in snap.RecentTransactions)
                {
                    result.Add(new TreasuryTransactionRecord
                    {
                        UtcTicks    = tx.UtcTicks,
                        Username    = tx.Username ?? "",
                        Kind        = tx.Kind     ?? "",
                        Amount      = tx.Amount,
                        ItemDefName = tx.ItemDefName ?? "",
                        Note        = tx.Note ?? "",
                    });
                }
            }
            return result;
        }

        public bool DepositSilver (string u, int amount, string note = "") => KmhSdkGate.Run("treasury deposit",  u, () => Features.Treasury.TreasuryStore.DepositSilver (u, amount, note));
        public bool WithdrawSilver(string u, int amount, string note = "") => KmhSdkGate.Run("treasury withdraw", u, () => Features.Treasury.TreasuryStore.WithdrawSilver(u, amount, note));
        public bool WithdrawItem  (string u, string def, int qty, string note = "") => KmhSdkGate.Run("treasury item withdraw", u, () => Features.Treasury.TreasuryStore.WithdrawItem (u, def, qty, note));

        // The same item-key rules a player's deposit meets, or an extension could bank silver as an item stack.
        public bool DepositItem(string u, string def, int qty, string note = "")
            => Util.KmhSafe.IsItemKey(def) && !Items.KmhItemSafety.IsSilverDef(def)
               && Items.KmhItemSafety.IsCompactDepositSafe(Util.ItemKey.DefOf(def), out _)
               && KmhSdkGate.Run("treasury item deposit", u, () => Features.Treasury.TreasuryStore.DepositItem(u, def, qty, note));
    }

    // The router gates inbound packets; an extension reaches the same stores without passing through it.
    internal static class KmhSdkGate
    {
        private static readonly object _lock = new object();
        private static readonly Util.KmhRateWindow _log = new Util.KmhRateWindow();

        // Through admission, so a reset refuses an extension as it refuses a player and waits for a move it started.
        // A staff freeze or ban stops the account's value moves at every ingress, an extension's included.
        private static Maintenance.KmhValueOps.Scope Begin(string what, string account, out string refusal)
        {
            refusal = !string.IsNullOrEmpty(account) && (Features.Moderation.BanGate.IsBannedAccount(account)
                                                         || Features.Moderation.KmhEconomyGuard.IsFrozen(account))
                ? $"'{account}' is banned or frozen" : null;
            Maintenance.KmhValueOps.Scope op = refusal == null ? Maintenance.KmhValueOps.Begin(Maintenance.KmhIngress.Sdk, out refusal) : null;
            if (op != null) return op;
            // One line a minute per call site: an extension retrying in a loop must not bury the console.
            bool say;
            lock (_lock) say = _log.Allow(what, System.DateTime.UtcNow.Ticks, 1, 60);
            if (say) Diagnostics.ServerLog.Warn($"SDK: refused an extension's {what} - {refusal}");
            return null;
        }

        public static bool Run(string what, string account, Func<bool> move) { using (Maintenance.KmhValueOps.Scope op = Begin(what, account, out _)) return op != null && move(); }
        public static long Run(string what, string account, Func<long> move) { using (Maintenance.KmhValueOps.Scope op = Begin(what, account, out _)) return op != null ? move() : 0L; }

        public static bool Run(string what, string account, out string reason, Func<(bool ok, string why)> move)
        {
            using (Maintenance.KmhValueOps.Scope op = Begin(what, account, out reason))
            {
                if (op == null) return false;
                (bool ok, string why) = move();
                reason = why;
                return ok;
            }
        }
    }

    internal sealed class MarketplaceApiImpl : IMarketplaceApi
    {
        public IReadOnlyList<MarketplaceListingRecord> GetOpenListings(string callerUsername)
        {
            Features.Marketplace.Dto.MarketplaceSnapshot snap =
                Features.Marketplace.MarketplaceStore.BuildSnapshot(callerUsername ?? "");
            List<MarketplaceListingRecord> result = new List<MarketplaceListingRecord>();
            if (snap?.Listings != null)
            {
                foreach (Features.Marketplace.Dto.MarketplaceListing l in snap.Listings)
                {
                    result.Add(new MarketplaceListingRecord
                    {
                        Id                = l.Id,
                        SellerUsername    = l.SellerUsername    ?? "",
                        SellerTreasuryKey = l.SellerTreasuryKey ?? "",
                        ItemDefName       = l.ItemDefName       ?? "",
                        RemainingQty      = l.RemainingQty,
                        OriginalQty       = l.OriginalQty,
                        UnitPriceSilver   = l.UnitPriceSilver,
                        ListedUtcTicks    = l.ListedUtcTicks,
                        ExpiresUtcTicks   = l.ExpiresUtcTicks,
                        Visibility        = l.Visibility ?? "public",
                    });
                }
            }
            return result;
        }

        public long Post(string seller, string def, int qty, int price, string visibility = "public", int expiresHours = 0)
            => KmhSdkGate.Run("marketplace post", seller, () => Features.Marketplace.MarketplaceStore.Post(seller, def, qty, price, visibility, expiresHours));

        public bool Cancel(string caller, long listingId)
            => KmhSdkGate.Run("marketplace cancel", caller, () => Features.Marketplace.MarketplaceStore.Cancel(caller, listingId));

        public bool Buy(string buyer, long listingId, int qty, out string sellerUsername)
        {
            string seller = null;
            bool ok = KmhSdkGate.Run("marketplace buy", buyer, () => Features.Marketplace.MarketplaceStore.Buy(buyer, listingId, qty, out seller));
            sellerUsername = seller;
            if (ok)
            {
                Features.Marketplace.MarketplaceHandler.PushTreasuryTo(buyer);
                Features.Marketplace.MarketplaceHandler.AfterSale(buyer, seller);
            }
            return ok;
        }
    }

    internal sealed class QuestApiImpl : IQuestApi
    {
        public IReadOnlyList<QuestRecord> GetVisibleQuests(string callerUsername)
        {
            Features.Quests.Dto.QuestSnapshot snap =
                Features.Quests.QuestStore.BuildSnapshot(callerUsername ?? "");
            List<QuestRecord> result = new List<QuestRecord>();
            if (snap?.Quests != null)
            {
                foreach (Features.Quests.Dto.QuestEntry q in snap.Quests)
                {
                    result.Add(new QuestRecord
                    {
                        Id                = q.Id,
                        Kind              = q.Kind              ?? "",
                        State             = q.State             ?? "",
                        Visibility        = q.Visibility        ?? "public",
                        PosterUsername    = q.PosterUsername    ?? "",
                        PosterTreasuryKey = q.PosterTreasuryKey ?? "",
                        ClaimedByUsername = q.ClaimedByUsername ?? "",
                        Title             = q.Title             ?? "",
                        Description       = q.Description       ?? "",
                        BountySilver      = q.BountySilver,
                        TargetItemDefName = q.TargetItemDefName ?? "",
                        TargetItemQty     = q.TargetItemQty,
                        PostedUtcTicks    = q.PostedUtcTicks,
                        ExpiresUtcTicks   = q.ExpiresUtcTicks,
                    });
                }
            }
            return result;
        }

        // Posting escrows the poster's vault, so it is gated: a post landing mid-reset survives as a refundable bounty.
        public long PostDeliverItem(string poster, string title, string desc, int bounty,
                                    string targetDef, int targetQty, string visibility = "public", int expiresHours = 0)
            => Posted(poster, KmhSdkGate.Run("quest post", poster, () => Features.Quests.QuestStore.Post(poster, Features.Quests.Dto.QuestEntry.KindDeliverItem, visibility,
                title, desc, bounty, targetDef, targetQty, expiresHours)));

        public long PostBounty(string poster, string title, string desc, int bounty,
                               string visibility = "public", int expiresHours = 0)
            => Posted(poster, KmhSdkGate.Run("quest post", poster, () => Features.Quests.QuestStore.Post(poster, Features.Quests.Dto.QuestEntry.KindBounty, visibility,
                title, desc, bounty, targetItemDefName: "", targetItemQty: 0, expiresInHours: expiresHours)));

        // Boards and the poster's vault refresh as for a player's post; QuestsPosted counts when another verified account completes it.
        private static long Posted(string poster, long id)
        {
            if (id <= 0) return id;
            Features.Quests.QuestHandler.BroadcastSnapshot();
            Features.Treasury.TreasuryHandler.PushTo(poster);
            return id;
        }

        public bool Claim   (string user, long id) => KmhSdkGate.Run("quest claim",   user, () => Features.Quests.QuestStore.Claim   (user, id));
        public bool Submit  (string user, long id) => KmhSdkGate.Run("quest submit",  user, () => Features.Quests.QuestStore.Submit  (user, id, out _));
        public bool Approve (string user, long id) => KmhSdkGate.Run("quest approve", user, () => Features.Quests.QuestStore.Approve (user, id, out _));
        public bool Cancel  (string user, long id) => KmhSdkGate.Run("quest cancel",  user, () => Features.Quests.QuestStore.Cancel  (user, id));
    }

    internal sealed class GuildApiImpl : IGuildApi
    {
        public IReadOnlyList<GuildSummaryRecord> GetAll()
        {
            List<Features.Guilds.GuildStore.GuildSummary> rows = Features.Guilds.GuildStore.ComputeLeaderboard();
            List<GuildSummaryRecord> result = new List<GuildSummaryRecord>(rows.Count);
            foreach (Features.Guilds.GuildStore.GuildSummary g in rows)
            {
                result.Add(new GuildSummaryRecord
                {
                    Name           = g.Name,
                    MemberCount    = g.MemberCount,
                    TreasurySilver = g.TreasurySilver,
                });
            }
            return result;
        }

        public string CurrentGuildOf(string username) => Features.Guilds.GuildStore.CurrentGuildOf(username) ?? "";
        public bool   AreAllied(string a, string b)   => Features.Guilds.GuildStore.AreAllied(a, b);

        // Membership and rank decide who may spend a guild's silver later, so they are gated like a value move.
        public bool CreateGuild(string name)
            => KmhSdkGate.Run("guild create", null, () => Features.Guilds.GuildStore.CreateGuild(name));

        // Only the ranks the SDK documents: "owner" moves by transfer alone, and an unknown rank would grant nothing.
        private static readonly HashSet<string> AddableRanks = new HashSet<string>(StringComparer.Ordinal)
        {
            Features.Guilds.Dto.GuildMemberDto.RankMember, Features.Guilds.Dto.GuildMemberDto.RankOfficer,
            Features.Guilds.Dto.GuildMemberDto.RankModerator, Features.Guilds.Dto.GuildMemberDto.RankAdmin,
        };

        public bool AddMember(string username, string guildName, string rank = "member")
        {
            string r = string.IsNullOrWhiteSpace(rank) ? Features.Guilds.Dto.GuildMemberDto.RankMember : rank.Trim().ToLowerInvariant();
            return AddableRanks.Contains(r)
                && KmhSdkGate.Run("guild add member", username, () => Features.Guilds.GuildStore.AddMember(username, guildName, r));
        }

        public bool SetMotd(string guildName, string motd)
            => KmhSdkGate.Run("guild motd", null, () => Features.Guilds.GuildStore.SetMotdByName(guildName, motd));

        public long GetGuildSilver(string guildName)                      => Features.Treasury.TreasuryStore.GetGuildSilver(guildName);
        public bool DepositGuildSilver(string guildName, int amount, string contributor, string note = "")
            => KmhSdkGate.Run("guild vault deposit", contributor, () => Features.Treasury.TreasuryStore.DepositGuildSilver(guildName, amount, contributor, note));
        public bool WithdrawGuildSilver(string guildName, int amount, string actor, string note = "")
            => KmhSdkGate.Run("guild vault withdraw", actor, () => Features.Treasury.TreasuryStore.WithdrawGuildSilver(guildName, amount, actor, note));
    }

    internal sealed class LinkedAccountsApiImpl : ILinkedAccountsApi
    {
        // An extension may act as whoever these name, so every answer is the resolver's act answer.
        public bool   IsLinked(string username) => DiscordIdFor(username) != 0;
        // Named only when IsLinked says so, from the link the player acts through: the accepted Global one, else the code.
        public string DiscordDisplayFor(string username)
        {
            ulong id = DiscordIdFor(username);
            if (id == 0) return null;
            Features.LinkedAccounts.GlobalDiscordLink g = Features.LinkedAccounts.LinkedAccountsStore.GlobalLinkFor(username);
            if (g != null && g.IsAccepted && g.Snowflake == id)
            {
                string shown = Features.LinkedAccounts.DiscordIdentity.ShowName(g.DiscordUsername);
                return shown.Length > 0 ? shown : null;
            }
            return Features.LinkedAccounts.LinkedAccountsStore.TryGetLink(username, out string display) ? display : null;
        }
        public ulong  DiscordIdFor(string username)
            => Features.LinkedAccounts.DiscordIdentity.DiscordFor(username, Features.LinkedAccounts.DiscordIdentity.Act);
        public string UsernameByDiscordId(ulong discordId)
            => Features.LinkedAccounts.DiscordIdentity.PlayerFor(discordId, Features.LinkedAccounts.DiscordIdentity.Act);

        public async System.Threading.Tasks.Task<string> ConfirmForEconomyAsync(ulong discordId)
        {
            await Features.LinkedAccounts.DiscordIdentity.ConfirmForEconomyAsync(discordId).ConfigureAwait(false);
            return Features.LinkedAccounts.DiscordIdentity.PlayerFor(discordId, Features.LinkedAccounts.DiscordIdentity.Economy);
        }
    }

    internal sealed class PlayerStatsApiImpl : IPlayerStatsApi
    {
        public IReadOnlyList<PlayerStatRecord> GetAll()
        {
            Features.PlayerStats.Dto.PlayerStatsSnapshot snap = Features.PlayerStats.PlayerStatsStore.BuildSnapshot();
            List<PlayerStatRecord> result = new List<PlayerStatRecord>();
            if (snap?.Entries != null)
            {
                foreach (Features.PlayerStats.Dto.PlayerLeaderboardEntry e in snap.Entries)
                {
                    result.Add(new PlayerStatRecord
                    {
                        Username          = e.Username ?? "",
                        FirstSeenUtcTicks = e.FirstSeenUtcTicks,
                        SilverDonated     = e.SilverDonated,
                        SalesEarned       = e.SalesEarned,
                        MarketplaceSales  = e.MarketplaceSales,
                        QuestsCompleted   = e.QuestsCompleted,
                        QuestsPosted      = e.QuestsPosted,
                        SitesBuilt        = e.SitesBuilt,
                        SitesOwned        = e.SitesOwned,
                        OutpostsHeld      = e.OutpostsHeld,
                        FrontierCaptures  = e.FrontierCaptures,
                        WorkerXp          = e.WorkerXp,
                        EconomyScore      = e.EconomyScore,
                    });
                }
            }
            return result;
        }

        public void EnsurePlayer       (string u)               => Features.PlayerStats.PlayerStatsStore.EnsurePlayer(u);
        public void AddSilverDonated   (string u, long delta)   => Features.PlayerStats.PlayerStatsStore.AddSilverDonated(u, delta);
        public void AddSalesEarned     (string u, long delta)   => Features.PlayerStats.PlayerStatsStore.AddSalesEarned(u, delta);
        public void BumpQuestsCompleted(string u)               => Features.PlayerStats.PlayerStatsStore.BumpQuestsCompleted(u);
        public void BumpQuestsPosted   (string u)               => Features.PlayerStats.PlayerStatsStore.BumpQuestsPosted(u);
    }

    internal sealed class ReputationApiImpl : IReputationApi
    {
        public int    ScoreOf(string username) => Features.Reputation.ReputationStore.Get(username).score;
        public string TierOf(string username)  => Features.Reputation.ReputationStore.Get(username).tier;

        public IReadOnlyList<ReputationRecord> GetAll()
        {
            List<ReputationRecord> result = new List<ReputationRecord>();
            foreach (Features.Reputation.Dto.ReputationEntryDto e in Features.Reputation.ReputationStore.BuildSnapshot().Entries)
                result.Add(new ReputationRecord { Username = e.Username, Score = e.Score, Tier = e.Tier });
            return result;
        }
    }

    internal sealed class SitesApiImpl : ISitesApi
    {
        private static SiteRecord ToRecord(Features.Sites.Dto.SiteEntry s) => new SiteRecord
        {
            Tile = s.Tile, OwnerUsername = s.OwnerUsername, OwnerGuild = Features.Sites.SiteStore.OwnerCurrentGuild(s),
            ItemDefName = s.ItemDefName, BaseAmountPerCycle = s.BaseAmountPerCycle, AccessMode = s.AccessMode,
            Workers = new List<string>(s.Workers), MaxWorkers = Features.Sites.SiteStore.MaxWorkersLive(s),
            ProductionMultiplier = s.ProductionMultiplier, EffectiveCycleMinutes = s.EffectiveCycleMinutes,
            TotalSilverGenerated = s.TotalSilverGenerated,
        };

        public IReadOnlyList<SiteRecord> GetAll()
        {
            List<SiteRecord> result = new List<SiteRecord>();
            foreach (Features.Sites.Dto.SiteEntry s in Features.Sites.SiteStore.AllForApi()) result.Add(ToRecord(s));
            return result;
        }

        public SiteRecord GetByTile(int tile)
        {
            Features.Sites.Dto.SiteEntry s = Features.Sites.SiteStore.GetForApi(tile);
            return s == null ? null : ToRecord(s);
        }

        public IReadOnlyList<SiteRecord> GetByOwner(string username)
        {
            List<SiteRecord> result = new List<SiteRecord>();
            foreach (Features.Sites.Dto.SiteEntry s in Features.Sites.SiteStore.AllForApi())
                if (Features.Sites.SiteOwnership.IsOwnedBy(s, username))
                    result.Add(ToRecord(s));
            return result;
        }
    }

    internal sealed class ItemLabelsApiImpl : IItemLabelsApi
    {
        public string LabelFor(string defName) => Features.ItemLabels.ItemLabelCache.LabelFor(defName);
        public bool   HasLabel(string defName) => !string.IsNullOrEmpty(defName) && Features.ItemLabels.ItemLabelCache.LabelFor(defName) != defName;
        public int    Count                    => Features.ItemLabels.ItemLabelCache.Count;
        public string ResolveDefNameByQuery(string query, out List<string> candidates)
            => Features.ItemLabels.ItemLabelCache.ResolveDefNameByQuery(query, out candidates);
    }

    internal sealed class AuctionApiImpl : IAuctionApi
    {
        private static AuctionRecord ToRecord(Features.Auctions.Dto.AuctionDto a) => new AuctionRecord
        {
            Id = a.Id, SellerUsername = a.SellerUsername, SellerTreasuryKey = a.SellerTreasuryKey,
            ItemDefName = a.ItemDefName, StuffDefName = a.StuffDefName, QualityIndex = a.QualityIndex, Qty = a.Qty,
            StartingBid = a.StartingBid, MinIncrement = a.MinIncrement, BuyoutSilver = a.BuyoutSilver,
            CurrentBid = a.CurrentBid, HighBidder = a.HighBidder, BidCount = a.BidCount,
            ListedUtcTicks = a.ListedUtcTicks, EndsUtcTicks = a.EndsUtcTicks, Visibility = a.Visibility,
        };

        public IReadOnlyList<AuctionRecord> GetOpenAuctions(string callerUsername)
        {
            List<AuctionRecord> result = new List<AuctionRecord>();
            foreach (Features.Auctions.Dto.AuctionDto a in Features.Auctions.AuctionStore.BuildSnapshot(callerUsername).Auctions)
                result.Add(ToRecord(a));
            return result;
        }

        public long Post(string sellerUsername, string itemDefName, string stuffDefName, int quality, int qty,
                         long startingBid, long minIncrement, long buyoutSilver, int durationHours, string visibility = "public")
            => KmhSdkGate.Run("auction post", sellerUsername, () => Features.Auctions.AuctionStore.Post(sellerUsername, itemDefName, stuffDefName, quality, qty,
                                                   startingBid, minIncrement, buyoutSilver, durationHours, visibility).id);

        public bool Bid(string bidderUsername, long auctionId, long amount, out string reason)
        {
            Features.Auctions.AuctionStore.BidResult placed = null;
            bool ok = KmhSdkGate.Run("auction bid", bidderUsername, out reason, () =>
            {
                placed = Features.Auctions.AuctionStore.Bid(bidderUsername, auctionId, amount);
                return (placed.Ok, placed.Reason);
            });
            if (ok)
            {
                Features.Auctions.AuctionHandler.PushUser(bidderUsername);
                Features.Auctions.AuctionHandler.AfterBid(placed);
            }
            return ok;
        }

        public bool Cancel(string sellerUsername, long auctionId, out string reason)
            => KmhSdkGate.Run("auction cancel", sellerUsername, out reason, () => Features.Auctions.AuctionStore.Cancel(sellerUsername, auctionId));
    }

    internal sealed class WorldApiImpl : IWorldApi
    {
        private const string Actor = "extension";

        private static WorldEventRecord ToRecord(Features.World.Dto.WorldEventDto e) => new WorldEventRecord
        {
            Id = e.Id, Type = e.Type, Title = e.Title, Description = e.Description, Magnitude = e.Magnitude,
            Target = e.Target, StartedUtcTicks = e.StartedUtcTicks, EndsUtcTicks = e.EndsUtcTicks,
        };

        private static ServerQuestRecord ToRecord(Features.World.Dto.ServerQuestDto q) => new ServerQuestRecord
        {
            Id = q.Id, Kind = q.Kind, Objective = q.Objective, Title = q.Title, Description = q.Description,
            TargetDefName = q.TargetDefName, GoalQty = q.GoalQty, ProgressQty = q.ProgressQty,
            RewardPool = q.RewardPool, State = q.State, Winner = q.Winner, EndsUtcTicks = q.EndsUtcTicks,
            Contributors = new Dictionary<string, int>(q.Contributors, StringComparer.OrdinalIgnoreCase),
        };

        public IReadOnlyList<WorldEventRecord> GetActiveEvents()
        {
            List<WorldEventRecord> result = new List<WorldEventRecord>();
            foreach (Features.World.Dto.WorldEventDto e in Features.World.WorldStore.ActiveEvents()) result.Add(ToRecord(e));
            return result;
        }

        public IReadOnlyList<ServerQuestRecord> GetServerQuests()
        {
            List<ServerQuestRecord> result = new List<ServerQuestRecord>();
            foreach (Features.World.Dto.ServerQuestDto q in Features.World.WorldStore.BuildSnapshot().ServerQuests) result.Add(ToRecord(q));
            return result;
        }

        public bool FireEvent(string type, double magnitude, string target, int durationMinutes, out string reason)
            => KmhSdkGate.Run("world event", null, out reason, () => Features.World.WorldEngine.FireEvent(type, magnitude, target, durationMinutes, Actor));

        public bool EndEvent(string type, out string reason)
            => KmhSdkGate.Run("world event end", null, out reason, () => Features.World.WorldEngine.EndEvent(type));

        // Creating one reserves silver from the house pool and ending one returns it, so both are value moves.
        public bool CreateQuest(string kind, string objective, string targetDefName, int goalQty, long reward,
                                int durationMinutes, string title, string description, out string reason)
            => KmhSdkGate.Run("world quest create", null, out reason, () => Features.World.WorldEngine.CreateWorldQuest(kind, objective, targetDefName, goalQty,
                                                                                                      reward, durationMinutes, title, description, Actor));

        public bool EndQuest(long questId, out string reason)
            => KmhSdkGate.Run("world quest end", null, out reason, () => Features.World.WorldEngine.EndWorldQuest(questId, Actor));

        public bool   IsTaxHoliday()                            => Features.World.WorldStore.IsTaxHoliday();
        public double MarketPayoutMultiplierFor(string itemDef) => Features.World.WorldStore.MarketPayoutMultiplierFor(itemDef);
    }
}
