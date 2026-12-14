using System;
using System.Collections.Generic;
using KMH.Sdk.Server;
using KMH.Sdk.Server.Hooks;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Features.Guilds;
using KMHServerAddon.Features.Moderation;
using KMHServerAddon.Features.Treasury;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Extensibility
{
    internal static class KmhExtensionCompatSelfTest
    {
        public static List<(string, bool, string)> Run()
        {
            var r = new List<(string, bool, string)>();

            r.Add(("Compat: baseline target loads",
                   KmhExtensionCompat.IsCompatible(KmhExtensionCompat.Baseline), $"baseline {KmhExtensionCompat.Baseline}"));
            r.Add(("Compat: current target loads",
                   KmhExtensionCompat.IsCompatible(KmhExtensionCompat.Current), $"current {KmhExtensionCompat.Current}"));
            r.Add(("Compat: newer-than-server refused",
                   !KmhExtensionCompat.IsCompatible(KmhExtensionCompat.Current + 1), "target Current+1"));
            r.Add(("Compat: older-than-minimum refused",
                   !KmhExtensionCompat.IsCompatible(KmhExtensionCompat.Minimum - 1), "target Minimum-1"));

            bool explainAgrees = KmhExtensionCompat.Explain(KmhExtensionCompat.Current) == "compatible"
                              && KmhExtensionCompat.Explain(KmhExtensionCompat.Current + 1) != "compatible"
                              && KmhExtensionCompat.Explain(KmhExtensionCompat.Minimum - 1) != "compatible";
            r.Add(("Compat: Explain matches the gate", explainAgrees, ""));

            r.Check("Extensions: load order is top-level first, then by name ignoring case, as v1.3.1.1 listed them on Windows", () =>
            {
                string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kmh-ext-order");
                string P(params string[] parts) => System.IO.Path.Combine(root, System.IO.Path.Combine(parts));
                string[] order = ExtensionLoader.LoadOrder(root, new[] { P("sub", "a.dll"), P("Zeta.dll"), P("alpha.dll"), P("Beta.dll") });
                string got = string.Join(" ", order.Select(p => System.IO.Path.GetRelativePath(root, p).Replace('\\', '/')));
                return (got == "alpha.dll Beta.dll Zeta.dll sub/a.dll", got);
            });

            r.Check("Extensions: a throwing Name or Register loads nothing and leaves no hook, handler or event subscription behind", () =>
            {
                int before = ExtensionLoader.Loaded.Count;
                var hooksBefore = KmhHooks.Instance.Counts();
                int subsBefore = KmhEventBus.Instance.SubscribersForTest();
                ThrowsInRegister.Kind = "selftest.ext-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                ExtensionLoader.TryInstantiate(typeof(ThrowsInName), "selftest.dll");
                ExtensionLoader.TryInstantiate(typeof(ThrowsInRegister), "selftest.dll");
                int subsLeft = KmhEventBus.Instance.SubscribersForTest() - subsBefore;
                if (ThrowsInRegister.Kept != null) ThrowsInRegister.Kept.Events.PlayerLeft += _ => { };
                int lateLeft = KmhEventBus.Instance.SubscribersForTest() - subsBefore;
                bool clean = ExtensionLoader.Loaded.Count == before && KmhHooks.Instance.Counts() == hooksBefore
                          && !KmhRouter.IsRegistered(ThrowsInRegister.Kind) && subsLeft == 0 && lateLeft == 0;
                return (clean && ThrowsInRegister.Reached, $"reached={ThrowsInRegister.Reached} loaded={ExtensionLoader.Loaded.Count - before} " +
                        $"hooksSame={KmhHooks.Instance.Counts() == hooksBefore} handler={KmhRouter.IsRegistered(ThrowsInRegister.Kind)} " +
                        $"subscriptionsLeft={subsLeft} lateSubscriptionsLeft={lateLeft}");
            });

            r.Check("Extensions: an extension's event subscriptions reach the bus, stay once it loads, and can be dropped", () =>
            {
                int before = KmhEventBus.Instance.SubscribersForTest();
                var host = new KmhServerHost("selftest");
                Action<KMH.Sdk.Server.Events.SeasonRolledEvent> heard = _ => { };
                host.Events.SeasonRolled += heard;
                int during = KmhEventBus.Instance.SubscribersForTest() - before;
                host.CommitRegistrations();
                int kept = KmhEventBus.Instance.SubscribersForTest() - before;
                host.Events.SeasonRolled -= heard;
                int after = KmhEventBus.Instance.SubscribersForTest() - before;
                return (during == 1 && kept == 1 && after == 0, $"whileRegistering={during} afterLoad={kept} afterUnsubscribe={after}");
            });

            // I-123: the ban follows the Discord account into extension commands, as it does into every core command.
            r.Check("Extensions: a Discord command reaches an extension as nobody while a banned account still names that Discord", () =>
            {
                var links = Features.LinkedAccounts.LinkedAccountsStore.SnapshotForTest();
                List<BanEntry> bans = BanStore.SnapshotForTest();
                string cmd = "selftest-ext-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                const ulong Discord = 990_000_000_000_123UL;
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Features.LinkedAccounts.GlobalDiscordLink Link(string gid) => new Features.LinkedAccounts.GlobalDiscordLink
                    { GlobalId = gid, DiscordId = Discord.ToString(), DiscordUsername = "probe", AccountVerifiedAtUnix = now - 60,
                      DiscordCheckedAtUnix = now - 60, Consent = Features.LinkedAccounts.GlobalDiscordLink.Accepted };
                string seen = null;
                string Dispatch()
                {
                    seen = null;
                    Features.Discord.DiscordExtensionCommands.TryDispatch(new Features.Discord.KmhDiscordMessage
                        { Author = new Features.Discord.KmhDiscordUser { Id = Discord } }, cmd, new[] { cmd });
                    return seen;
                }
                try
                {
                    Features.Discord.DiscordExtensionCommands.Register("selftest", cmd, c => seen = c.LinkedUsername);
                    Features.LinkedAccounts.LinkedAccountsStore.SetGlobalLink("selftest_ext_dave", Link(new string('2', 32)));
                    string clean = Dispatch();
                    BanStore.Add(new BanEntry { Username = "selftest_ext_banned", Reason = "selftest", AtUnix = now }, out _);
                    var paused = Link(new string('1', 32));
                    paused.SuspendedAtUnix = now;
                    Features.LinkedAccounts.LinkedAccountsStore.SetGlobalLink("selftest_ext_banned", paused);
                    string banned = Dispatch();
                    bool ok = clean == "selftest_ext_dave" && banned == "";
                    return (ok, $"before the ban='{clean}' with a banned account naming the Discord='{banned}' (want '')");
                }
                finally
                {
                    Features.Discord.DiscordExtensionCommands.UnregisterForTest(cmd);
                    BanStore.RestoreForTest(bans);
                    Features.LinkedAccounts.LinkedAccountsStore.RestoreForTest(links);
                }
            });
            r.Check("SDK: a frozen account's value moves are refused with the real reason; unfrozen they go through", () =>
            {
                string u = "kmh-selftest-sdkfreeze-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var host = new KmhServerHost("selftest");
                try
                {
                    KmhEconomyGuard.Freeze(u, "selftest", "selftest", out _);
                    bool frozenDeposit = host.Treasury.DepositSilver(u, 50, "selftest");
                    bool frozenBid = host.Auctions.Bid(u, long.MaxValue, 10, out string why);
                    KmhEconomyGuard.Unfreeze(u, out _);
                    bool thawed = host.Treasury.DepositSilver(u, 50, "selftest");
                    long silver = host.Treasury.GetSilver(u);
                    return (!frozenDeposit && !frozenBid && (why ?? "").Contains("frozen") && thawed && silver == 50,
                            $"frozenDeposit={frozenDeposit} bid='{why}' thawed={thawed} silver={silver}");
                }
                finally { KmhEconomyGuard.Unfreeze(u, out _); TreasuryStore.PurgeOwnerForTest(u); }
            });

            r.Check("SDK: an extension's sale reaches the seller's notice as a player's does; its quest post leaves QuestsPosted to the extension", () =>
            {
                string tag = Guid.NewGuid().ToString("N").Substring(0, 8);
                string seller = "kmh-selftest-sdksale-s" + tag, buyer = "kmh-selftest-sdksale-b" + tag, rival = "kmh-selftest-sdksale-r" + tag;
                var host = new KmhServerHost("selftest");
                long listing = 0, quest = 0, auction = 0;
                try
                {
                    host.Treasury.DepositItem(seller, "Steel", 10, "selftest");
                    host.Treasury.DepositSilver(buyer, 500, "selftest");
                    listing = host.Marketplace.Post(seller, "Steel", 5, 2);
                    int notices = Features.Notifications.NotificationStore.PeekForUser(seller).Count;
                    bool bought = listing > 0 && host.Marketplace.Buy(buyer, listing, 5, out _);
                    bool told = Features.Notifications.NotificationStore.PeekForUser(seller).Count == notices + 1;

                    int Posted() => host.PlayerStats.GetAll().FirstOrDefault(p => p.Username == buyer)?.QuestsPosted ?? 0;
                    host.PlayerStats.EnsurePlayer(buyer);
                    int before = Posted();
                    quest = host.Quests.PostBounty(buyer, "Selftest bounty", "selftest", 10);
                    bool counted = quest > 0 && Posted() == before;

                    host.Treasury.DepositSilver(rival, 500, "selftest");
                    auction = host.Auctions.Post(seller, "Steel", "", 0, 2, 10, 1, 0, 24);
                    bool first = auction > 0 && host.Auctions.Bid(buyer, auction, 10, out _);
                    int buyerNotices = Features.Notifications.NotificationStore.PeekForUser(buyer).Count;
                    bool outbid = first && host.Auctions.Bid(rival, auction, 20, out _)
                               && Features.Notifications.NotificationStore.PeekForUser(buyer).Count == buyerNotices + 1;
                    return (bought && told && counted && outbid,
                            $"bought={bought} sellerTold={told} questsPostedUnchanged={counted} outbidTold={outbid} (quest {quest}, auction {auction})");
                }
                finally
                {
                    if (quest > 0) host.Quests.Cancel(buyer, quest);
                    if (auction > 0) Features.Auctions.AuctionStore.SettleNow(auction);
                    foreach (string u in new[] { seller, buyer, rival })
                    {
                        Features.Notifications.NotificationStore.ClearUser(u);
                        Features.PlayerStats.PlayerStatsStore.RemoveUser(u);
                        TreasuryStore.PurgeOwnerForTest(u);
                    }
                }
            });

            r.Check("SDK: guild members join only at a documented rank, never as a second owner", () =>
            {
                string tag = Guid.NewGuid().ToString("N").Substring(0, 8);
                string owner = "kmh-selftest-sdkrank-o" + tag, a = "kmh-selftest-sdkrank-a" + tag, b = "kmh-selftest-sdkrank-b" + tag;
                string g = "SdkRank" + tag;
                var host = new KmhServerHost("selftest");
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(owner, g, out string err)) return (false, "seed: " + err);
                    bool asOwner = host.Guilds.AddMember(a, g, "owner");
                    bool asOfficer = host.Guilds.AddMember(b, g, " Officer ");
                    string rank = GuildStore.RankOf(b);
                    return (!asOwner && string.IsNullOrEmpty(GuildStore.CurrentGuildOf(a)) && asOfficer && rank == "officer",
                            $"owner={asOwner} officer={asOfficer} rank={rank}");
                }
                finally
                {
                    foreach (string u in new[] { a, b, owner }) { GuildStore.Leave(u, out _); TreasuryStore.PurgeOwnerForTest(u); }
                    TreasuryStore.PurgeOwnerForTest(g);
                }
            });

            r.Check("SDK: an item deposit meets the player path's item rules", () =>
            {
                string u = "kmh-selftest-sdkitem-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var host = new KmhServerHost("selftest");
                try
                {
                    bool silver = host.Treasury.DepositItem(u, "Silver", 10, "selftest");
                    bool phantomOut = host.Treasury.WithdrawSilver(u, 5, "selftest") || host.Treasury.WithdrawItem(u, "Steel", 1, "selftest");
                    bool phantom = TreasuryStore.HasVaultForTest(TreasuryStore.PersonalKeyFor(u));
                    bool steel = host.Treasury.DepositItem(u, "Steel", 10, "selftest");
                    return (!silver && !phantomOut && !phantom && steel,
                            $"silverAsItem={silver} refusedWithdrawLeftVault={phantom} steel={steel}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(u); }
            });

            return r;
        }

        private sealed class ThrowsInName : IKmhServerExtension
        {
            public string Name => throw new InvalidOperationException("selftest");
            public string Version => "1.0.0";
            public void Register(IKmhServerHost host) { }
            public void Shutdown() { }
        }

        private sealed class ThrowsInRegister : IKmhServerExtension
        {
            internal static string Kind;
            internal static bool Reached;
            // The host it was handed, as an extension's own thread could keep it after Register threw.
            internal static IKmhServerHost Kept;
            public string Name => "selftest-throws-in-register";
            public string Version => "1.0.0";
            public void Register(IKmhServerHost host)
            {
                Kept = host;
                host.Hooks.OnWant(_ => KmhHookVerdict.Deny("selftest"));
                host.RegisterHandler(Kind, (c, e) => { });
                host.Events.PlayerJoined += _ => { };
                host.Events.TreasuryChanged += _ => { };
                Reached = true;
                throw new InvalidOperationException("selftest");
            }
            public void Shutdown() { }
        }
    }
}
