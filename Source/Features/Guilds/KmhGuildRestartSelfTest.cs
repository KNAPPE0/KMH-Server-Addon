using System;
using System.Collections.Generic;
using KMHServerAddon.Features.Guilds.Dto;
using KMHServerAddon.Features.Treasury;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Features.Guilds
{
    // Across a cut write and a reload FROM DISK, silver ends in the vault or with the member: never nowhere, never twice.
    internal static class KmhGuildRestartSelfTest
    {
        private const string Perk = "worker_xp_bonus";

        private static string User(string tag) => $"selftest_gr{tag}_" + Guid.NewGuid().ToString("N").Substring(0, 8);
        private static string Name() => "selftest gr " + Guid.NewGuid().ToString("N").Substring(0, 6);

        private static void Restart() { GuildStore.LoadFromDisk(); TreasuryStore.LoadFromDisk(); }
        private static void Recover() { GuildStore.RecoverPendingPerks(); GuildStore.RecoverPendingPerks(); }

        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe)
            {
                try { (bool ok, string detail) = probe(); r.Add((name, ok, detail)); }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally { GuildStore.AtPerkPhaseForTest = null; }
            }

            (string Owner, string Guild) Seed(int vault)
            {
                string o = User("o"), g = Name();
                if (!GuildStore.CreateGuildAndJoinAsAdmin(o, g, out string why)) throw new InvalidOperationException("guild: " + why);
                if (!TreasuryStore.DepositGuildSilver(g, vault, o, "selftest seed")) throw new InvalidOperationException("seed vault");
                return (o, g);
            }
            void Drop(string o, string g) { GuildStore.Leave(o, out _); TreasuryStore.PurgeOwnerForTest(o); TreasuryStore.PurgeOwnerForTest(g); }

            // A member whose rank has a daily cap, so the withdrawal writes its tally before the silver moves.
            string CappedMember(string o, string g)
            {
                string m = User("m");
                if (!GuildStore.SaveSettings(o, new GuildSettingsDto { MemberDailyWithdrawCap = 500 })) throw new InvalidOperationException("cap");
                if (!GuildStore.AddMember(m, g)) throw new InvalidOperationException("member");
                return m;
            }

            Check("Guild restart: a withdrawal moves vault to member in one write, and a reload agrees", () =>
            {
                (string o, string g) = Seed(1000);
                string m = CappedMember(o, g);
                try
                {
                    bool ok1 = GuildStore.WithdrawFromGuild(m, 300, out string why);
                    Restart();
                    bool ok = ok1 && TreasuryStore.GetGuildSilver(g) == 700 && TreasuryStore.GetPersonalSilver(m) == 300;
                    return (ok, $"withdrew={ok1} ({why}) vault={TreasuryStore.GetGuildSilver(g)} member={TreasuryStore.GetPersonalSilver(m)}");
                }
                finally { GuildStore.Leave(m, out _); TreasuryStore.PurgeOwnerForTest(m); Drop(o, g); }
            });

            foreach (string file in new[] { "guilds", "treasury" })
                Check($"Guild restart: a withdrawal whose {file} write fails moves nothing, before or after a reload", () =>
                {
                    (string o, string g) = Seed(1000);
                    string m = CappedMember(o, g);
                    try
                    {
                        string target = file == "guilds" ? KmhDataPaths.GuildsFile : KmhDataPaths.TreasuryFile;
                        bool ok1;
                        using (JsonFileStore.FailWritesForTest(p => (file == "guilds" ? p == target : KmhDataPaths.IsTreasuryStorePath(p)) ? "selftest" : null))
                            ok1 = GuildStore.WithdrawFromGuild(m, 300, out _);
                        bool liveOk = TreasuryStore.GetGuildSilver(g) == 1000 && TreasuryStore.GetPersonalSilver(m) == 0;
                        Restart();
                        bool diskOk = TreasuryStore.GetGuildSilver(g) == 1000 && TreasuryStore.GetPersonalSilver(m) == 0;
                        // The refused attempt must not have used up the day's cap either.
                        bool capKept = GuildStore.WithdrawFromGuild(m, 500, out string why2);
                        bool ok = !ok1 && liveOk && diskOk && capKept;
                        return (ok, $"refused={!ok1} live={liveOk} afterReload={diskOk} fullCapAfter={capKept} ({why2})");
                    }
                    finally { GuildStore.Leave(m, out _); TreasuryStore.PurgeOwnerForTest(m); Drop(o, g); }
                });

            // G-D7: a hand-edited Guilds.json can null any section; the guild must still load, build and take a member.
            Check("Guild restart: a hand-edited guild with null sections and a null member row loads and keeps working", () =>
            {
                (string o, string g) = Seed(100);
                string m = User("m");
                try
                {
                    var file = Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(KmhDataPaths.GuildsFile));
                    bool edited = false;
                    foreach (Newtonsoft.Json.Linq.JToken row in file.GetValue("guilds", StringComparison.OrdinalIgnoreCase))
                        if ((string)row["name"] == g)
                        {
                            foreach (string section in new[] { "perks", "settings", "relationships", "pending_invites", "invite_meta" }) row[section] = null;
                            ((Newtonsoft.Json.Linq.JArray)row["members"]).Add(Newtonsoft.Json.Linq.JValue.CreateNull());
                            edited = true;
                        }
                    System.IO.File.WriteAllText(KmhDataPaths.GuildsFile, file.ToString());
                    Restart();
                    GuildSnapshot built = GuildStore.BuildEnvelopeFor(o)?.Guild;
                    bool joined = GuildStore.AddMember(m, g);
                    bool ok = edited && built != null && built.Members.TrueForAll(x => x != null) && built.Perks != null && joined;
                    return (ok, $"edited={edited} built={built != null} members={built?.Members.Count} perks={built?.Perks != null} joined={joined}");
                }
                finally { GuildStore.Leave(m, out _); Drop(o, g); }
            });

            // Every actor path starts from ActorGuildLocked: a player in no guild is told so, never judged by a rank in someone's guild.
            Check("Guild authority: a player in no guild is refused every guild action as not in a guild, and no vault moves", () =>
            {
                (string o, string g) = Seed(1000);
                string stranger = User("x");
                try
                {
                    const string NotIn = "You are not in a guild.";
                    var wrong = new List<string>();
                    void Expect(string what, bool acted, string why) { if (acted || why != NotIn) wrong.Add($"{what}: acted={acted} ({why})"); }
                    var hall = GuildStore.SetGuildHall(stranger, 123); Expect("hall", hall.ok, hall.reason);
                    var noHall = GuildStore.RemoveGuildHall(stranger); Expect("remove hall", noHall.ok, noHall.reason);
                    Expect("invite", GuildStore.Invite(stranger, User("t"), out _, out string inviteWhy, out _), inviteWhy);
                    Expect("open join", GuildStore.SetOpenJoin(stranger, true, out string openWhy), openWhy);
                    Expect("kick", GuildStore.Kick(stranger, o, out string kickWhy), kickWhy);
                    Expect("perk", GuildStore.BuyPerk(stranger, Perk, out string perkWhy, out _, out _), perkWhy);
                    // The hall rule may answer first here, so only the outcome is pinned.
                    if (GuildStore.WithdrawFromGuild(stranger, 100, out string drawWhy)) wrong.Add($"withdraw: acted ({drawWhy})");
                    Expect("motd", GuildStore.SetMotd(stranger, "x", out string motdWhy), motdWhy);
                    Expect("settings", GuildStore.SaveSettings(stranger, new GuildSettingsDto(), out string setWhy), setWhy);
                    Expect("silver", GuildStore.CanMoveGuildSilver(stranger, out string silverWhy), silverWhy);
                    bool fed = GuildStore.FederationRank(stranger, false, out string code, out string fedWhy);
                    Expect("federation", fed || code != "guild.none", fedWhy);
                    bool vaultKept = TreasuryStore.GetGuildSilver(g) == 1000 && TreasuryStore.GetPersonalSilver(stranger) == 0;
                    return (wrong.Count == 0 && vaultKept, wrong.Count == 0 ? $"vault {TreasuryStore.GetGuildSilver(g)}" : string.Join("; ", wrong));
                }
                finally { TreasuryStore.PurgeOwnerForTest(stranger); Drop(o, g); }
            });

            int cost = GuildPerksDto.CostFor(0);
            foreach (string phase in new[] { "recorded", "charged" })
                Check($"Guild restart: a perk purchase cut at '{phase}' and reloaded is charged once and applied, or neither", () =>
                {
                    (string o, string g) = Seed(50_000);
                    try
                    {
                        GuildStore.AtPerkPhaseForTest = ph => { if (ph == phase) throw new OperationCanceledException("selftest"); };
                        try { GuildStore.BuyPerk(o, Perk, out _, out _, out _); } catch (OperationCanceledException) { }
                        GuildStore.AtPerkPhaseForTest = null;
                        Restart();
                        Recover();
                        long vault = TreasuryStore.GetGuildSilver(g);
                        int level = GuildStore.PerkLevelForTest(g, Perk);
                        bool ok = phase == "recorded" ? vault == 50_000 && level == 0 : vault == 50_000 - cost && level == 1;
                        ok &= GuildStore.PendingPerkCountForTest == 0;
                        return (ok, $"vault {vault} (cost {cost}), level {level}, pending {GuildStore.PendingPerkCountForTest}");
                    }
                    finally { Drop(o, g); }
                });

            Check("Guild restart: a perk whose guild save fails after the charge is applied once from its record after a reload", () =>
            {
                (string o, string g) = Seed(50_000);
                IDisposable failing = null;
                try
                {
                    GuildStore.AtPerkPhaseForTest = ph => { if (ph == "charged") failing = JsonFileStore.FailWritesForTest(p => p == KmhDataPaths.GuildsFile ? "selftest" : null); };
                    bool bought = GuildStore.BuyPerk(o, Perk, out string why, out _, out _);
                    failing?.Dispose(); failing = null;
                    GuildStore.AtPerkPhaseForTest = null;
                    Restart();
                    Recover();
                    long vault = TreasuryStore.GetGuildSilver(g);
                    int level = GuildStore.PerkLevelForTest(g, Perk);
                    bool ok = bought && vault == 50_000 - cost && level == 1 && GuildStore.PendingPerkCountForTest == 0;
                    return (ok, $"bought={bought} ({why}) vault {vault} level {level}");
                }
                finally { failing?.Dispose(); Drop(o, g); }
            });

            Check("Guild restart: a charged perk overtaken by another purchase is refunded once, not applied twice", () =>
            {
                (string o, string g) = Seed(50_000);
                try
                {
                    GuildStore.AtPerkPhaseForTest = ph => { if (ph == "charged") throw new OperationCanceledException("selftest"); };
                    try { GuildStore.BuyPerk(o, Perk, out _, out _, out _); } catch (OperationCanceledException) { }
                    GuildStore.AtPerkPhaseForTest = null;
                    // A second purchase lands at the same priced level first, so the interrupted one no longer fits.
                    bool second = GuildStore.BuyPerk(o, Perk, out string why, out _, out _);
                    Restart();
                    Recover();
                    long vault = TreasuryStore.GetGuildSilver(g);
                    int level = GuildStore.PerkLevelForTest(g, Perk);
                    bool ok = second && level == 1 && vault == 50_000 - cost && GuildStore.PendingPerkCountForTest == 0;
                    return (ok, $"second={second} ({why}) level {level} vault {vault} (want {50_000 - cost})");
                }
                finally { Drop(o, g); }
            });

            // ABA: a same-named guild can replace the buyer's between record and charge, so the charge follows the incarnation.
            Check("Guild ABA: a perk paused after its record, across a disband and a same-named new guild, charges neither and pays nobody", () =>
            {
                (string oA, string g) = Seed(50_000);
                string oB = User("b");
                try
                {
                    GuildStore.AtPerkPhaseForTest = ph =>
                    {
                        if (ph != "recorded") return;
                        GuildStore.Leave(oA, out _);
                        if (!GuildStore.CreateGuildAndJoinAsAdmin(oB, g, out string w)) throw new InvalidOperationException("recreate: " + w);
                        if (!TreasuryStore.DepositGuildSilver(g, 50_000, oB, "selftest seed B")) throw new InvalidOperationException("seed B");
                    };
                    bool bought = GuildStore.BuyPerk(oA, Perk, out string why, out _, out _);
                    GuildStore.AtPerkPhaseForTest = null;
                    long vaultB = TreasuryStore.GetGuildSilver(g), personalA = TreasuryStore.GetPersonalSilver(oA);
                    int levelB = GuildStore.PerkLevelForTest(g, Perk);
                    int holds = Recovery.RecoveryStore.ForUser(oA).Count;
                    Restart(); Recover();
                    bool stable = TreasuryStore.GetGuildSilver(g) == vaultB && TreasuryStore.GetPersonalSilver(oA) == personalA
                               && GuildStore.PerkLevelForTest(g, Perk) == levelB;
                    bool ok = !bought && vaultB == 50_000 && levelB == 0 && personalA == 50_000 && holds == 0 && stable
                           && GuildStore.PendingPerkCountForTest == 0;
                    return (ok, $"bought={bought} ({why}) newGuildVault={vaultB} newGuildLevel={levelB} oldOwnerPersonal={personalA} "
                              + $"holds={holds} stableAfterReload={stable} pending={GuildStore.PendingPerkCountForTest}");
                }
                finally { GuildStore.Leave(oB, out _); TreasuryStore.PurgeOwnerForTest(oB); Recovery.RecoveryStore.ClearUser(oA); Drop(oA, g); }
            });

            Check("Guild ABA: a perk charged and then orphaned by a disband is held once for an admin, not paid to whoever bought it", () =>
            {
                (string oA, string g) = Seed(50_000);
                try
                {
                    GuildStore.AtPerkPhaseForTest = ph => { if (ph == "charged") GuildStore.Leave(oA, out _); };
                    bool bought = GuildStore.BuyPerk(oA, Perk, out string why, out _, out _);
                    GuildStore.AtPerkPhaseForTest = null;
                    Restart(); Recover(); Recover();
                    long personalA = TreasuryStore.GetPersonalSilver(oA);
                    var holds = Recovery.RecoveryStore.ForUser(oA);
                    long held = 0; foreach (var h in holds) if (h.Kind == "silver") held += h.Silver;
                    bool ok = !bought && personalA == 50_000 - cost && holds.Count == 1 && held == cost
                           && GuildStore.PendingPerkCountForTest == 0;
                    return (ok, $"bought={bought} ({why}) handedBack={personalA} (want {50_000 - cost}) holds={holds.Count} held={held} (want {cost})");
                }
                finally { Recovery.RecoveryStore.ClearUser(oA); Drop(oA, g); }
            });

            Check("Guild ABA: a donation checked against one guild and booked after a same-named guild replaced it is refused", () =>
            {
                (string oA, string g) = Seed(1);
                string donor = User("d"), oB = User("b");
                string txn = "selftestdon" + Guid.NewGuid().ToString("N").Substring(0, 12);
                try
                {
                    if (!GuildStore.AddMember(donor, g)) return (false, "member");
                    if (!TreasuryStore.DepositSilver(donor, 1000)) return (false, "fund");
                    GuildStore.AfterDonationCheckForTest = _ =>
                    {
                        GuildStore.AfterDonationCheckForTest = null;
                        GuildStore.Leave(donor, out _); GuildStore.Leave(oA, out _);
                        if (!GuildStore.CreateGuildAndJoinAsAdmin(oB, g, out string w)) throw new InvalidOperationException("recreate: " + w);
                    };
                    bool booked = GuildStore.DepositToGuild(donor, 300, out string why, default, txn);
                    GuildStore.AfterDonationCheckForTest = null;
                    TreasuryStore.ConfirmDeposits(donor, new[] { txn });
                    long vaultB = TreasuryStore.GetGuildSilver(g), donorSilver = TreasuryStore.GetPersonalSilver(donor);
                    bool ok = !booked && vaultB == 0 && donorSilver == 1000;
                    return (ok, $"booked={booked} ({why}) newGuildVault={vaultB} (want 0) donor={donorSilver} (want 1000)");
                }
                finally
                {
                    GuildStore.AfterDonationCheckForTest = null;
                    GuildStore.Leave(oB, out _); TreasuryStore.PurgeOwnerForTest(oB); TreasuryStore.PurgeOwnerForTest(donor); Drop(oA, g);
                }
            });

            Check("Guild ABA: a pending donation left by a crash mid-disband is returned before a same-named guild can take it", () =>
            {
                (string oA, string g) = Seed(1);
                string donor = User("d"), oB = User("b");
                string txn = "selftestdon" + Guid.NewGuid().ToString("N").Substring(0, 12);
                try
                {
                    if (!GuildStore.AddMember(donor, g)) return (false, "member");
                    if (!TreasuryStore.DepositSilver(donor, 1000)) return (false, "fund");
                    if (!TreasuryStore.BeginPendingGuildDonation(donor, g, 300, txn, out string w)) return (false, "begin: " + w);
                    GuildStore.Leave(donor, out _);
                    // The disband commits and the process dies after the vault hand-back, before the name's clean-up.
                    GuildStore.AfterVaultHandBackForTest = _ => throw new OperationCanceledException("selftest crash");
                    try { GuildStore.Leave(oA, out _); } catch (OperationCanceledException) { }
                    GuildStore.AfterVaultHandBackForTest = null;
                    Restart();
                    // A new guild takes the name, and the old donation's save confirmation lands before its clean-up does.
                    GuildStore.AfterCreateCommitForTest = _ => TreasuryStore.ConfirmDeposits(donor, new[] { txn });
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(oB, g, out w)) return (false, "recreate: " + w);
                    GuildStore.AfterCreateCommitForTest = null;
                    long vaultB = TreasuryStore.GetGuildSilver(g), donorSilver = TreasuryStore.GetPersonalSilver(donor);
                    Restart();
                    bool stable = TreasuryStore.GetGuildSilver(g) == vaultB && TreasuryStore.GetPersonalSilver(donor) == donorSilver;
                    bool ok = vaultB == 0 && donorSilver == 1000 && stable;
                    return (ok, $"newGuildVault={vaultB} (want 0) donor={donorSilver} (want 1000) stableAfterReload={stable}");
                }
                finally
                {
                    GuildStore.AfterVaultHandBackForTest = null; GuildStore.AfterCreateCommitForTest = null;
                    GuildStore.Leave(oB, out _); TreasuryStore.PurgeOwnerForTest(oB); TreasuryStore.PurgeOwnerForTest(donor); Drop(oA, g);
                }
            });

            Check("Guild ABA: a pending donation recorded without its guild's incarnation goes back to the donor, never to a name", () =>
            {
                (string oA, string g) = Seed(1);
                string donor = User("d");
                string txn = "selftestdon" + Guid.NewGuid().ToString("N").Substring(0, 12);
                try
                {
                    if (!GuildStore.AddMember(donor, g)) return (false, "member");
                    if (!TreasuryStore.DepositSilver(donor, 1000)) return (false, "fund");
                    if (!TreasuryStore.BeginPendingGuildDonation(donor, g, 300, txn, out string w)) return (false, "begin: " + w);
                    // As a row written by an older build, which recorded only the name.
                    if (!TreasuryStore.ForgetPendingGuildIdentityForTest(donor, txn)) return (false, "no pending row");
                    int confirmed = TreasuryStore.ConfirmDeposits(donor, new[] { txn });
                    long vault = TreasuryStore.GetGuildSilver(g), donorSilver = TreasuryStore.GetPersonalSilver(donor);
                    bool ok = vault == 1 && donorSilver == 1000;
                    return (ok, $"confirmed={confirmed} guildVault={vault} (want 1) donor={donorSilver} (want 1000)");
                }
                finally { GuildStore.Leave(donor, out _); TreasuryStore.PurgeOwnerForTest(donor); Drop(oA, g); }
            });

            long Donated(string u) => PlayerStats.PlayerStatsStore.BuildSnapshot().Entries.Find(e => e?.Username == u)?.SilverDonated ?? 0;
            long Tally(string u) => GuildStore.BuildEnvelopeFor(u).Guild?.Members.Find(x => x.Username == u)?.SilverContributed ?? -1;

            // 'leave' refused an Owner of a populated guild, so a vanished Owner kept the guild leaderless for good.
            Check("Guild staff: removing an absent Owner hands the guild to its senior member instead of failing", () =>
            {
                (string o, string g) = Seed(1);
                string m = User("m");
                var lines = new List<string>();
                try
                {
                    if (!GuildStore.AddMember(m, g)) return (false, "member");
                    Maintenance.KmhPlayerCleanup.RemoveGuilds(o, true, lines.Add);
                    bool gone = string.IsNullOrEmpty(GuildStore.CurrentGuildOf(o));
                    bool heir = string.Equals(GuildStore.RankOf(m), GuildMemberDto.RankOwner, StringComparison.OrdinalIgnoreCase)
                             && string.Equals(GuildStore.CurrentGuildOf(m), g, StringComparison.OrdinalIgnoreCase);
                    return (gone && heir, $"ownerRemoved={gone} heirOwnsGuild={heir} :: {string.Join(" | ", lines)}");
                }
                finally { GuildStore.Leave(m, out _); TreasuryStore.PurgeOwnerForTest(m); Drop(o, g); }
            });

            // The last member gets the vault back on disband, so create-donate-leave was free "Silver donated".
            Check("Guild stats: a disband that hands the vault back to its last member takes the donation stat back too", () =>
            {
                (string o, string g) = Seed(500);
                try
                {
                    GuildStore.FinalizeDonation(o, g, 500, GuildStore.IncarnationOf(g));
                    long donated = Donated(o);
                    bool left = GuildStore.Leave(o, out string why);
                    long after = Donated(o);
                    bool ok = donated == 500 && left && after == 0;
                    return (ok, $"donated {donated}, after the disband {after} (want 0), left={left} ({why})");
                }
                finally { GuildStore.Leave(o, out _); TreasuryStore.PurgeOwnerForTest(o); TreasuryStore.PurgeOwnerForTest(g); PlayerStats.PlayerStatsStore.RemoveUser(o); }
            });

            // The tally only grew, so a member who took their silver back still owned a share of what the others put in.
            Check("Guild shares: a withdrawal nets the member's donated tally, and a new season zeroes every tally", () =>
            {
                (string o, string g) = Seed(1000);
                string m = CappedMember(o, g);
                try
                {
                    GuildStore.FinalizeDonation(m, g, 400, GuildStore.IncarnationOf(g));
                    GuildStore.FinalizeDonation(o, g, 600, GuildStore.IncarnationOf(g));
                    bool drew = GuildStore.WithdrawFromGuild(m, 300, out string why);
                    long afterDraw = Tally(m);
                    Restart();
                    long reloaded = Tally(m);
                    GuildStore.ClearForNewSeason();
                    bool ok = drew && afterDraw == 100 && reloaded == 100 && Tally(m) == 0 && Tally(o) == 0;
                    return (ok, $"withdrew={drew} ({why}); tally after taking 300 of 400 = {afterDraw}, after a reload {reloaded} (want 100); after the season m={Tally(m)} o={Tally(o)}");
                }
                finally
                {
                    GuildStore.Leave(m, out _); TreasuryStore.PurgeOwnerForTest(m); Drop(o, g);
                    PlayerStats.PlayerStatsStore.RemoveUser(m); PlayerStats.PlayerStatsStore.RemoveUser(o);
                }
            });

            // The escrow netted the tally and ledger down; its refund put the silver back but left them netted.
            Check("Guild shares: a refunded connected escrow gives back the tally and ledger credit its escrow took", () =>
            {
                (string o, string g) = Seed(1000);
                string marker = "selftest-escrow-" + Guid.NewGuid().ToString("N");
                try
                {
                    GuildStore.FinalizeDonation(o, g, 1000, GuildStore.IncarnationOf(g));
                    bool took = GuildStore.EscrowForFederation(o, 400, marker, out _, out string why);
                    long during = Tally(o);
                    bool back = GuildStore.RefundFederationEscrow(g, 400, o, marker + GuildStore.RefundSuffix, DateTime.UtcNow.Ticks);
                    long ledger = Contributions.KmhGuildContributionLedger.SummaryFor(g, o).Silver;
                    bool ok = took && back && during == 600 && Tally(o) == 1000 && ledger == 1000;
                    return (ok, $"escrow={took} ({why}) tally {during} -> after refund {Tally(o)} (want 1000), ledger {ledger} (want 1000)");
                }
                finally { Drop(o, g); PlayerStats.PlayerStatsStore.RemoveUser(o); }
            });

            // Donating under one name and withdrawing under another of the same account kept the donation on the board.
            Check("Guild stats: a withdrawal by another name of the same Global account nets that account's donation", () =>
            {
                (string o, string g) = Seed(1000);
                string a1 = User("a"), a2 = User("a"), id = "selftest-global-twin-" + Guid.NewGuid().ToString("N");
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                try
                {
                    Global.KmhKnownIdentities.Learn(a1, id, now);
                    Global.KmhKnownIdentities.Learn(a2, id, now);
                    if (!GuildStore.SaveSettings(o, new GuildSettingsDto { MemberDailyWithdrawCap = 500 })) return (false, "cap");
                    if (!GuildStore.AddMember(a1, g) || !GuildStore.AddMember(a2, g)) return (false, "members");
                    GuildStore.FinalizeDonation(a1, g, 300, GuildStore.IncarnationOf(g));
                    long donated = Donated(a1);
                    bool drew = GuildStore.WithdrawFromGuild(a2, 300, out string why);
                    bool ok = donated == 300 && drew && Donated(a1) == 0;
                    return (ok, $"donated {donated}; withdrew as the other name={drew} ({why}); donated after {Donated(a1)} (want 0)");
                }
                finally
                {
                    foreach (string u in new[] { a1, a2 }) { GuildStore.Leave(u, out _); TreasuryStore.PurgeOwnerForTest(u); PlayerStats.PlayerStatsStore.RemoveUser(u); }
                    Drop(o, g);
                }
            });

            // Repair kept one guild in the map but left the other guild's row: unkickable, and its Owner could never leave.
            Check("Guild repair: a member listed by a second guild loses only the stale row, so that guild's Owner can leave again", () =>
            {
                (string oA, string gA) = Seed(1);
                (string oB, string gB) = Seed(1);
                try
                {
                    GuildStore.InjectMemberRowForTest(gB, oA, GuildMemberDto.RankMember);
                    GuildStore.RepairMembership(out List<string> notes);
                    bool stale = GuildStore.ListsMemberForTest(gB, oA), kept = GuildStore.ListsMemberForTest(gA, oA);
                    bool mapped = string.Equals(GuildStore.CurrentGuildOf(oA), gA, StringComparison.OrdinalIgnoreCase);
                    bool canLeave = GuildStore.Leave(oB, out string why);
                    bool ok = !stale && kept && mapped && canLeave;
                    return (ok, $"staleRowGone={!stale} keptAtHome={kept} mapped={mapped} otherOwnerLeft={canLeave} ({why}) :: {string.Join(" | ", notes)}");
                }
                finally { Drop(oB, gB); Drop(oA, gA); }
            });

            // Standings are emptied by a season reset, so an invite or mail to anyone offline since then was refused.
            Check("Guild invite: a player not seen since the season reset is found by their RWT account, a stranger is not", () =>
            {
                string away = User("away");
                var accounts = new Dictionary<string, Identity.StaffRegistry.RwtAccount>(StringComparer.Ordinal)
                    { { away, new Identity.StaffRegistry.RwtAccount(false, false) } };
                try
                {
                    Identity.StaffRegistry.AccountsForTest(accounts);
                    string found = PlayerStats.PlayerStatsStore.KnownOrAccountName("  " + away.ToUpperInvariant() + " ");
                    bool none = PlayerStats.PlayerStatsStore.KnownOrAccountName(User("nobody")) == null;
                    bool wired = Maintenance.KmhIlReader.CallsMadeBy(typeof(GuildHandler).FullName, "OnInvite").Contains("KnownOrAccountName")
                              && Maintenance.KmhIlReader.CallsMadeBy(typeof(Patches.Patch_PM_Chat_GuildCommands).FullName, "HandleInvite").Contains("KnownOrAccountName")
                              && Maintenance.KmhIlReader.CallsMadeBy(typeof(Mail.MailHandler).FullName, "OnSend").Contains("KnownOrAccountName");
                    bool ok = found == away && none && wired;
                    return (ok, $"found '{found}' (want '{away}'), stranger refused={none}, invite/chat/mail wired={wired}");
                }
                finally { Identity.StaffRegistry.AccountsForTest(null); }
            });

            // The tile was taken whatever the rule, and never checked against quest sites as Set Hall is.
            Check("Guild create: a hall is never placed on a reserved quest-site tile; a server requiring one refuses it", () =>
            {
                string q = User("q"), o1 = User("o"), o2 = User("o"), g1 = Name(), g2 = Name();
                int tile = 770000 + new Random().Next(0, 9999);
                bool require = Economy.EconomyConfig.Current.GuildHall.RequireToCreateGuild;
                try
                {
                    World.QuestSiteStore.Replace(q, new[] { tile }, null, null, DateTime.UtcNow);
                    bool made = GuildStore.CreateGuildAndJoinAsAdmin(o1, g1, out string why1, tile);
                    bool noHall = GuildStore.AllGuildHallStatus().Exists(x => string.Equals(x.Name, g1, StringComparison.OrdinalIgnoreCase) && !x.HasHall);
                    Economy.EconomyConfig.Current.GuildHall.RequireToCreateGuild = true;
                    bool refused = !GuildStore.CreateGuildAndJoinAsAdmin(o2, g2, out string why2, tile);
                    bool ok = made && noHall && refused;
                    return (ok, $"created={made} ({why1}) withoutHall={noHall}; required-hall create refused={refused} ({why2})");
                }
                finally
                {
                    Economy.EconomyConfig.Current.GuildHall.RequireToCreateGuild = require;
                    World.QuestSiteStore.ClearForTest(q);
                    Drop(o1, g1); Drop(o2, g2);
                }
            });

            // A wipe, reset or repair changes guilds behind the players' backs; the one re-push list must carry the guild view.
            Check("Guild view: the shared re-push sends every connected player's guild again", () =>
            {
                bool wired = Maintenance.KmhIlReader.CallsMadeBy(typeof(Maintenance.KmhRepush).FullName, "All").Contains("BroadcastAll");
                return (wired, wired ? "" : "KmhRepush.All never re-sends guilds - an heir's Hall stays stale");
            });

            return r;
        }
    }
}
