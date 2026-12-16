using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using KMHServerAddon.Features.PlayerStats;
using KMHServerAddon.Features.PlayerStats.Dto;

namespace KMHServerAddon.Features.Leaderboards
{
    internal static class KmhLeaderboardSelfTest
    {
        public static List<(string, bool, string)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe)
            {
                try { (bool ok, string detail) = probe(); r.Add((name, ok, detail)); }
                catch (Exception ex) { r.Add((name, false, $"threw {ex.GetType().Name}: {ex.Message}")); }
            }
            LeaderboardRowDto Row(string name, long value) => new LeaderboardRowDto { Name = name, Value = value };
            LeaderboardEngine.Inputs Players(params (string Name, long Sales)[] rows)
            {
                var inputs = new LeaderboardEngine.Inputs { Season = 4, SeasonStartedTicks = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc).Ticks,
                                                            Now = new DateTime(2026, 10, 13, 12, 0, 0, DateTimeKind.Utc) };
                foreach ((string n, long s) in rows) inputs.Players.Add(new PlayerLeaderboardEntry { Username = n, SalesEarned = s, GuildName = "Ironclad" });
                return inputs;
            }

            Check("leaderboards: every category has a unique URL-safe key, a known unit and source, and a value", () =>
            {
                var bad = new List<string>();
                var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string[] units = { LeaderboardUnit.Silver, LeaderboardUnit.Count, LeaderboardUnit.Points, LeaderboardUnit.Hours, LeaderboardUnit.Days };
                foreach (LeaderboardCategory c in LeaderboardCatalog.All)
                {
                    if (!Regex.IsMatch(c.Key ?? "", "^[a-z0-9]+(-[a-z0-9]+)*$") || !keys.Add(c.Key)) bad.Add("key " + c.Key);
                    if (!units.Contains(c.Unit)) bad.Add(c.Key + " unit " + c.Unit);
                    if (c.Source != LeaderboardSource.Verified && c.Source != LeaderboardSource.Reported) bad.Add(c.Key + " source");
                    bool built = c.Scope == LeaderboardScope.Guild || c.Key == LeaderboardCatalog.Reputation;
                    if (!built && c.PlayerValue == null) bad.Add(c.Key + " has no value");
                    if (string.IsNullOrWhiteSpace(c.Title) || string.IsNullOrWhiteSpace(c.Description)) bad.Add(c.Key + " text");
                }
                return (bad.Count == 0 && keys.Count >= 20, $"{keys.Count} categories" + (bad.Count > 0 ? "; " + string.Join(", ", bad) : ""));
            });

            Check("leaderboards: requests in one window share one build, and each name is judged hidden once", () =>
            {
                int asked = 0;
                Func<string, bool> hidden = LeaderboardEngine.Memo(n => { asked++; return n == "banned"; });
                bool memo = hidden("banned") && hidden("BANNED") && !hidden("ann") && !hidden("ann") && asked == 2;
                LeaderboardEngine.ForgetCacheForTest();
                int before = LeaderboardHandler.BuildsForTest;
                LeaderboardsSnapshot a = LeaderboardHandler.Cached(), b = LeaderboardHandler.Cached();
                int builds = LeaderboardHandler.BuildsForTest - before;
                bool live = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Leaderboards.LeaderboardEngine", "Live").Contains("Memo")
                         && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Leaderboards.LeaderboardHandler", "OnRequest").Contains("Cached");
                return (memo && builds == 1 && ReferenceEquals(a, b) && live, $"lookups={asked} (2 expected) builds={builds} wired={live}");
            });

            Check("leaderboards: unchanged standings keep their build and time (so a holder is told unchanged); a real change is a new build", () =>
            {
                string who = "selftest_lbu_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                try
                {
                    LeaderboardEngine.ForgetCacheForTest();
                    LeaderboardsSnapshot a = LeaderboardHandler.Cached();
                    LeaderboardEngine.ForgetCacheForTest();
                    LeaderboardsSnapshot b = LeaderboardHandler.Cached();
                    string ha = SubProtocol.KmhEnvelope.Hashed(SubProtocol.KmhProtocol.Kind.LeaderboardsSnapshot, a).Hash;
                    string hb = SubProtocol.KmhEnvelope.Hashed(SubProtocol.KmhProtocol.Kind.LeaderboardsSnapshot, b).Hash;
                    bool kept = ReferenceEquals(a, b) && ha == hb && a.GeneratedUnix > 0;

                    Global.KmhKnownIdentities.Learn(who, "selftest-global-" + who, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    Global.KmhKnownIdentities.NotePlayed(who, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    PlayerStatsStore.EnsurePlayer(who);
                    PlayerStatsStore.AddSalesEarned(who, 12345);
                    LeaderboardEngine.ForgetCacheForTest();
                    LeaderboardsSnapshot c = LeaderboardHandler.Cached();
                    bool rebuilt = !ReferenceEquals(b, c) && c.GeneratedUnix >= b.GeneratedUnix;
                    return (kept && rebuilt, $"unchanged kept={kept} (same hash={ha == hb}) changed rebuilt={rebuilt}");
                }
                finally { PlayerStatsStore.RemoveUser(who); LeaderboardEngine.ForgetCacheForTest(); }
            });

            Check("leaderboards: highest first, equal values share a rank, the next rank skips, and input order changes nothing", () =>
            {
                var rows = new List<LeaderboardRowDto> { Row("bob", 50), Row("Alice", 90), Row("carol", 50), Row("dave", 10), Row("Eve", 90) };
                List<LeaderboardRowDto> a = LeaderboardEngine.Rank(rows.Select(x => Row(x.Name, x.Value)));
                rows.Reverse();
                List<LeaderboardRowDto> b = LeaderboardEngine.Rank(rows.Select(x => Row(x.Name, x.Value)));
                string Fmt(List<LeaderboardRowDto> l) => string.Join(" ", l.Select(x => $"{x.Rank}:{x.Name}"));
                return (Fmt(a) == "1:Alice 1:Eve 3:bob 3:carol 5:dave" && Fmt(a) == Fmt(b), Fmt(a));
            });

            Check("leaderboards: nobody is ranked for nothing - zero, negative and nameless rows are dropped", () =>
            {
                List<LeaderboardRowDto> l = LeaderboardEngine.Rank(new[] { Row("a", 0), Row("b", -5), Row("", 9), Row("  ", 9), Row("c", 1) });
                return (l.Count == 1 && l[0].Name == "c" && l[0].Rank == 1, string.Join(",", l.Select(x => x.Name)));
            });

            Check("leaderboards: a banned player is on no board, and the rest close up behind them", () =>
            {
                LeaderboardEngine.Inputs inputs = Players(("ann", 300), ("cheat", 900), ("bea", 200));
                inputs.Hidden = n => n == "cheat";
                LeaderboardBoardDto b = LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), inputs);
                string got = string.Join(" ", b.Rows.Select(x => $"{x.Rank}:{x.Name}"));
                return (got == "1:ann 2:bea" && b.Total == 2, got);
            });

            Check("leaderboards: simulated accounts never rank whatever their file says, and a guild ranks on verified people once per account", () =>
            {
                var file = new Simulation.SimulatedAccountsFile { ExcludeFromRankings = true, Accounts = new List<string> { " Sim_Ada ", "" } };
                long at = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                // Fresh ids each run: the store outlives a run and refreshes a name at most daily.
                string run = Guid.NewGuid().ToString("N").Substring(0, 6), annId = "selftest-global-ann-" + run;
                Global.KmhKnownIdentities.Learn("ann", annId, at);
                Global.KmhKnownIdentities.Learn("bea", "selftest-global-bea-" + run, at);
                Global.KmhKnownIdentities.Learn("sim_ada", "selftest-global-sim-" + run, at);
                foreach (string who in new[] { "ann", "bea", "sim_ada" }) Global.KmhKnownIdentities.NotePlayed(who, at);
                using (Simulation.SimulatedAccounts.UseForTest(file))
                {
                    string Board()
                    {
                        LeaderboardEngine.Inputs inputs = Players(("ann", 300), ("sim_ada", 900), ("bea", 200));
                        inputs.Hidden = LeaderboardEngine.HiddenNow();
                        inputs.GuildRows.Add(new Guilds.GuildStore.GuildSummary { Name = "Bots", MemberCount = 9, AllSimulated = true });
                        inputs.GuildRows.Add(new Guilds.GuildStore.GuildSummary { Name = "Mixed", MemberCount = 3, RankedMembers = 2 });
                        string guilds = string.Join(",", LeaderboardEngine.Build(LeaderboardCatalog.Find(LeaderboardCatalog.GuildMembers), inputs).Rows.Select(x => $"{x.Name}={x.Value}"));
                        return string.Join(" ", LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), inputs).Rows.Select(x => $"{x.Rank}:{x.Name}")) + " | " + guilds;
                    }
                    string off = Board();
                    file.ExcludeFromRankings = false;
                    string asked = Board();
                    string roles = Simulation.SimulatedAccounts.WithRoles("Sim_Ada:admin;Boss:owner");
                    string badges = Simulation.SimulatedAccounts.WithBadge("");
                    bool ok = off == "1:ann 2:bea | Mixed=2" && asked == off && roles == "Sim_Ada:admin;Boss:owner;Sim_Ada:sim"
                           && badges == "sim:SIM:929bab" && !Simulation.SimulatedAccounts.IsSimulated("ann")
                           && !Simulation.SimulatedAccounts.IsPerson("SIM_ADA") && Simulation.SimulatedAccounts.IsPerson("ann")
                           && !Simulation.SimulatedAccounts.IsPerson("");
                    string alt = "selftest_lbalt_" + Guid.NewGuid().ToString("N").Substring(0, 6), nobody = alt + "_x";
                    Global.KmhKnownIdentities.Learn(alt, annId, at);
                    Global.KmhKnownIdentities.NotePlayed(alt, at);
                    string idle = alt + "_i";
                    Global.KmhKnownIdentities.Learn(idle, "selftest-global-idle-" + alt, at);
                    int ranked = Guilds.GuildStore.RankedMembers(new List<string> { "SIM_ADA", "ann", "bea", alt, nobody, idle, "" });
                    bool guildRule = Guilds.GuildStore.AllSimulated(new List<string> { "SIM_ADA" })
                                  && !Guilds.GuildStore.AllSimulated(new List<string> { "sim_ada", "ann" })
                                  && ranked == 2 && Guilds.GuildStore.RankedMembers(new List<string> { "sim_ada" }) == 0
                                  && Guilds.GuildStore.RankedMembers(new List<string> { idle }) == 0
                                  && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Guilds.GuildStore", "ComputeLeaderboard", 1).Contains("RankedMembers");
                    return (ok && guildRule, $"default '{off}', file asks to rank '{asked}', roles '{roles}', badges '{badges}', ranked members {ranked}, guild rule {guildRule}");
                }
            });

            Check("leaderboards: one row per Global account, its most recently verified name; trades and contracts count only between two accounts", () =>
            {
                string salt = Guid.NewGuid().ToString("N").Substring(0, 6), a1 = "selftest_lba1_" + salt, a2 = "selftest_lba2_" + salt,
                       b = "selftest_lbb_" + salt, nobody = "selftest_lbn_" + salt, id = "selftest-global-a-" + salt;
                long at = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Global.KmhKnownIdentities.Learn(a1, id, at - 100);
                Global.KmhKnownIdentities.Learn(a2, id, at);
                Global.KmhKnownIdentities.Learn(b, "selftest-global-b-" + salt, at);
                foreach (string who in new[] { a1, a2, b }) Global.KmhKnownIdentities.NotePlayed(who, at);
                string idle = "selftest_lbi_" + salt;
                Global.KmhKnownIdentities.Learn(idle, "selftest-global-i-" + salt, at);
                LeaderboardEngine.Inputs inputs = Players((a1, 900), (a2, 300), (b, 200), (nobody, 800), (idle, 700));
                inputs.Hidden = LeaderboardEngine.HiddenNow();
                string got = string.Join(" ", LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), inputs).Rows.Select(x => $"{x.Rank}:{x.Name}"));
                var file = new Simulation.SimulatedAccountsFile { Accounts = new List<string> { b } };
                bool pairs = PlayerStatsStore.CountsBetween(a2, b) && !PlayerStatsStore.CountsBetween(a1, a2)
                          && !PlayerStatsStore.CountsBetween(a1, nobody) && PlayerStatsStore.CountsBetween(a1, "")
                          && !PlayerStatsStore.CountsBetween(a2, idle) && !PlayerStatsStore.CountsBetween(idle, b);
                using (Simulation.SimulatedAccounts.UseForTest(file)) pairs &= !PlayerStatsStore.CountsBetween(a2, b);
                bool wired = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Marketplace.MarketplaceStore", "Buy", 8).Contains("CountsBetween")
                          && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Quests.QuestStore", "Approve").Contains("CountCompletion");
                return (got == $"1:{a2} 2:{b}" && pairs && wired, $"board '{got}', pairs {pairs}, market wired {wired}");
            });

            // A second name of one account, or a free contract posted and completed between them, farmed reputation and "posted".
            Check("contracts: reputation, completions and 'Contracts posted' count only through the one two-account gate", () =>
            {
                Type qs = typeof(Quests.QuestStore);
                List<string> gate = Maintenance.KmhIlReader.CallsMadeBy(qs.FullName, "CountCompletion");
                bool gated = gate.Contains("CountsBetween") && gate.Contains("RecordCompleted") && gate.Contains("RecordContractCompleted")
                          && gate.Contains("BumpQuestsPosted");
                var bypass = new List<string>();
                foreach (System.Reflection.MethodInfo m in qs.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public
                                                                        | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                {
                    if (m.Name == "CountCompletion") continue;
                    List<string> calls = Maintenance.KmhIlReader.CallsMadeBy(m);
                    if (calls.Contains("RecordCompleted") || calls.Contains("RecordContractCompleted") || calls.Contains("BumpQuestsPosted")) bypass.Add(m.Name);
                }
                bool postFree = !Maintenance.KmhIlReader.CallsMadeBy(typeof(Quests.QuestHandler).FullName, "AfterPost").Contains("BumpQuestsPosted");
                bool ok = gated && bypass.Count == 0 && postFree;
                return (ok, $"gate {gated}; counted outside the gate in: {(bypass.Count == 0 ? "none" : string.Join(", ", bypass))}; a post alone counts nothing {postFree}");
            });

            Check("leaderboards: a person ranks only once Global has confirmed the account and this server saw its game run, and the row is kept", () =>
            {
                string salt = Guid.NewGuid().ToString("N").Substring(0, 6), known = "selftest_lbk_" + salt, unknown = "selftest_lbu_" + salt,
                       signedOnly = "selftest_lbs_" + salt, moved = "selftest_lbm_" + salt;
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), before = now - 2 * 86400;
                Global.KmhKnownIdentities.Learn(known, "selftest-global-" + known, before);
                Global.KmhKnownIdentities.NotePlayed(known, before);
                Global.KmhKnownIdentities.Learn(known, "selftest-global-" + known, now);
                Global.KmhKnownIdentities.Learn(moved, "selftest-global-" + moved, before);
                Global.KmhKnownIdentities.NotePlayed(moved, before);
                Global.KmhKnownIdentities.Learn(moved, "selftest-global-other-" + moved, now);
                Global.KmhKnownIdentities.Learn(signedOnly, "selftest-global-" + signedOnly, now);
                LeaderboardEngine.Inputs inputs = Players((known, 300), (unknown, 900), (signedOnly, 600), (moved, 500));
                inputs.Hidden = LeaderboardEngine.HiddenNow();
                string got = string.Join(" ", LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), inputs).Rows.Select(x => $"{x.Rank}:{x.Name}"));
                return (got == "1:" + known && inputs.Players.Count == 4, got);
            });

            Check("active time: only played seconds a verified session's own saves show, at rates a running game reaches, are credited", () =>
            {
                var c = new ServerClient(null, null, createListener: false);
                string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kmh-evidence-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                long t0 = DateTime.UtcNow.Ticks, sec = TimeSpan.TicksPerSecond;
                KmhGameplayEvidence.SaveClock Clock(long ticks, double played) => new KmhGameplayEvidence.SaveClock { Ticks = ticks, Interacting = played };
                try
                {
                    var V = new List<KmhGameplayEvidence.Verdict>();
                    V.Add(KmhGameplayEvidence.NoteSave(c, Clock(0, 0), Clock(6000, 100), t0));
                    KmhGameplayEvidence.Begin(c, t0);
                    V.Add(KmhGameplayEvidence.NoteSave(c, Clock(1000, 50), Clock(37000, 170), t0 + 600 * sec));
                    int credit = KmhGameplayEvidence.Credit(c, 500), after = KmhGameplayEvidence.Credit(c, 10);
                    bool playing = KmhGameplayEvidence.Playing(c, t0 + 600 * sec);
                    V.Add(KmhGameplayEvidence.NoteSave(c, null, Clock(37000, 170), t0 + 900 * sec));
                    V.Add(KmhGameplayEvidence.NoteSave(c, null, Clock(91000, 170), t0 + 1200 * sec));
                    bool afk = KmhGameplayEvidence.Running(c) && !KmhGameplayEvidence.Playing(c, t0 + 4000 * sec);
                    V.Add(KmhGameplayEvidence.NoteSave(c, null, Clock(92000, 1070), t0 + 1500 * sec));
                    V.Add(KmhGameplayEvidence.NoteSave(c, null, Clock(92000 + 400_000, 1080), t0 + 1800 * sec));
                    V.Add(KmhGameplayEvidence.NoteSave(c, null, Clock(10, 1090), t0 + 2100 * sec));
                    int implausible = KmhGameplayEvidence.Credit(c, 100);
                    string uploaded = KmhGameplayEvidence.SaveEntry(c, t0 + 2130 * sec);
                    KmhGameplayEvidence.Begin(c, t0);
                    string none = KmhGameplayEvidence.SaveEntry(c, t0 + 20 * sec) ?? "-";
                    KmhGameplayEvidence.Begin(c, t0, Clock(5000, 50.06));
                    string loaded = KmhGameplayEvidence.SaveEntry(c, t0 + 20 * sec);
                    V.Add(KmhGameplayEvidence.NoteSave(c, null, Clock(5, 5), t0 + 10 * sec));
                    KmhGameplayEvidence.Begin(c, t0, Clock(KmhGameplayEvidence.MaxEntryTicks + 1, 0));
                    string past = KmhGameplayEvidence.SaveEntry(c, t0) ?? "-";
                    string verdicts = string.Join(",", V);
                    string entries = $"{uploaded} {none} {loaded} {past}";
                    bool ok = verdicts == "Untracked,Played,Unchanged,Idle,Implausible,Implausible,Implausible,Baseline"
                           && credit == 120 && after == 0 && playing && afk && implausible == 0 && entries == "10:10900:30:u - 5000:500:20:b -";

                    string pn = "selftest_pn_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                    var pc = new ServerClient(null, null, createListener: false);
                    pc.GetData<UserFile>(new UserFile { Username = pn });
                    Global.KmhKnownIdentities.Learn(pn, "selftest-global-" + pn, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    KmhGameplayEvidence.Begin(pc, t0);
                    KmhGameplayEvidence.NoteSave(pc, Clock(0, 0), Clock(0, 0), t0 + 60 * sec);
                    bool notYet = !Global.KmhKnownIdentities.HasPlayed(pn);
                    KmhGameplayEvidence.NoteSave(pc, null, Clock(600, 0), t0 + 120 * sec);
                    bool ran = Global.KmhKnownIdentities.HasPlayed(pn);
                    KmhGameplayEvidence.Forget(pc);
                    ok &= notYet && ran;

                    const string Head = "<?xml version=\"1.0\" encoding=\"utf-8\"?><savegame><meta><gameVersion>1.6.4633</gameVersion></meta><game>"
                        + "<info><realPlayTimeInteracting>123.5</realPlayTimeInteracting></info><tickManager><ticksGame>456789</ticksGame></tickManager>";
                    byte[] plain = System.Text.Encoding.UTF8.GetBytes(Head + "<maps /></game></savegame>");
                    byte[] gz;
                    using (var ms = new System.IO.MemoryStream())
                    {
                        using (var z = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, true)) z.Write(plain, 0, plain.Length);
                        gz = ms.ToArray();
                    }
                    byte[] dtd = System.Text.Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><!DOCTYPE savegame [<!ENTITY t \"456789\">]>"
                        + "<savegame><game><info><realPlayTimeInteracting>1</realPlayTimeInteracting></info><tickManager><ticksGame>&t;</ticksGame></tickManager></game></savegame>");
                    byte[] misplaced = System.Text.Encoding.UTF8.GetBytes("<savegame><game><info><realPlayTimeInteracting>1</realPlayTimeInteracting></info>"
                        + "<other><ticksGame>5</ticksGame></other></game></savegame>");
                    byte[] untouched = System.Text.Encoding.UTF8.GetBytes("<savegame><game><info><permadeathMode>False</permadeathMode></info>"
                        + "<tickManager><ticksGame>77</ticksGame></tickManager></game></savegame>");
                    byte[] nan = System.Text.Encoding.UTF8.GetBytes("<savegame><game><info><realPlayTimeInteracting>NaN</realPlayTimeInteracting></info>"
                        + "<tickManager><ticksGame>77</ticksGame></tickManager></game></savegame>");
                    var p1 = KmhGameplayEvidence.ReadClock(plain);
                    var p2 = KmhGameplayEvidence.ReadClock(gz);
                    var p3 = KmhGameplayEvidence.ReadClock(untouched);
                    // RWT 26.11's own client wraps the .rws in its serializer: LZ4 in an ext 8, 16 or 32 by compressed size, or a plain bin.
                    byte[] bin = new byte[] { 0xc4, (byte)plain.Length }.Concat(plain).ToArray();
                    bool wrapped = plain.Length < 256 && KmhGameplayEvidence.ReadClock(bin)?.Ticks == 456789
                                && KmhGameplayEvidence.ReadClock(new byte[] { 0xc9, 0, 0, 0, 9, 99, 0xd2, 0, 0, 1, 0, 0xff, 0xff, 0xff }) == null
                                && KmhGameplayEvidence.ReadClock(new byte[] { 0xc7, 9, 98, 0xd2, 0, 0, 1, 0, 0x10, 0x3c }) == null;
#if RWT_RT
                    byte[] small = Serializer.ConvertObjectToBytes(plain, true);
                    var rng = new Random(7);
                    string noise = string.Concat(Enumerable.Range(0, 200_000).Select(_ => rng.Next(256).ToString("x2")));
                    byte[] large = Serializer.ConvertObjectToBytes(System.Text.Encoding.UTF8.GetBytes(Head + "<maps>" + noise + "</maps></game></savegame>"), true);
                    var x1 = KmhGameplayEvidence.ReadClock(small);
                    var x2 = KmhGameplayEvidence.ReadClock(large);
                    var x3 = KmhGameplayEvidence.ReadClock(large.Take(2000).ToArray());
                    // A pooled buffer that still holds a whole save: a short read must decode only its own bytes.
                    byte[] stale = new byte[KmhGameplayEvidence.HeadLimit + 4096], fresh = new byte[stale.Length], z1 = null, z2 = null;
                    Buffer.BlockCopy(large, 0, stale, 0, Math.Min(large.Length, stale.Length));
                    int reused = KmhGameplayEvidence.RwtHead(new System.IO.MemoryStream(large, 0, 40), stale, ref z1).Count;
                    int unused = KmhGameplayEvidence.RwtHead(new System.IO.MemoryStream(large, 0, 40), fresh, ref z2).Count;
                    wrapped &= small[0] == 0xc7 && large[0] == 0xc9 && x1?.Ticks == 456789 && x1?.Interacting == 123.5
                            && x2?.Ticks == 456789 && x3?.Interacting == 123.5 && reused == unused;
#endif
                    bool parse = p1?.Ticks == 456789 && p1?.Interacting == 123.5 && p2?.Ticks == 456789 && p2?.Interacting == 123.5
                              && p3?.Ticks == 77 && p3?.Interacting == 0 && KmhGameplayEvidence.ReadClock(nan) == null
                              && KmhGameplayEvidence.ReadClock(dtd) == null && KmhGameplayEvidence.ReadClock(misplaced) == null
                              && KmhGameplayEvidence.ReadClock(new byte[] { 1, 2, 3 }) == null && wrapped;

                    System.IO.Directory.CreateDirectory(dir);
                    string save = System.IO.Path.Combine(dir, "save.mpk");
                    Maintenance.KmhPlayerSaves.WriteAtomically(save, plain);
                    bool first = Maintenance.KmhPlayerSaves.TakeWrittenClocks(out var r1, out var w1) && r1 == null && w1?.Ticks == 456789
                              && !Maintenance.KmhPlayerSaves.TakeWrittenClocks(out _, out _);
                    Maintenance.KmhPlayerSaves.WriteAtomically(save, gz);
                    bool second = Maintenance.KmhPlayerSaves.TakeWrittenClocks(out var r2, out var w2) && r2?.Ticks == 456789 && w2?.Interacting == 123.5;

                    bool wired = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.PlayerStats.PlayerStatsHandler", "OnActive").Contains("Credit")
                              && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Maintenance.Patch_PM_Saves_ReceiveSave", "Postfix").Contains("NoteSave")
                              && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Global.KmhJoinTicketHandler", "Handle").Contains("Begin")
                              && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Global.KmhJoinTicketHandler", "Handle").Contains("StoredClock")
                              && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Global.KmhVerifiedPlayers", "Forget").Contains("Forget")
                              && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Global.KmhVerifiedPlayers", "SessionSaves").Contains("SaveEntry")
                              && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Global.KmhGlobalRegistrar", "BuildHeartbeat").Contains("SessionSaves");
                    return (ok && parse && first && second && wired,
                            $"verdicts {verdicts}, credit {credit}/{after}, playing {playing}, afk {afk}, after implausible {implausible}, entries '{entries}', "
                          + $"played note {ok}, parse {parse} (wrapped {wrapped}), upload clocks {first}/{second}, wired {wired}");
                }
                finally
                {
                    KmhGameplayEvidence.Forget(c);
                    try { if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, true); } catch (Exception) { }
                }
            });

            Check("reported colony numbers: taken only from a verified session whose game the server saw save, never older than its clock", () =>
            {
                string u = "selftest_cr_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                var c = new ServerClient(null, null, createListener: false);
                c.GetData<UserFile>(new UserFile { Username = u });
                long t0 = DateTime.UtcNow.Ticks;
                try
                {
                    var report = new ColonyReport { ColonyAgeDays = 500 };
                    bool unverified = !PlayerStatsHandler.Evidenced(c, report);
                    Global.KmhVerifiedPlayers.Record(c, "selftest-global-" + u, u);
                    KmhGameplayEvidence.Begin(c, t0);
                    bool noSave = !PlayerStatsHandler.Evidenced(c, report);
                    KmhGameplayEvidence.NoteSave(c, null, new KmhGameplayEvidence.SaveClock { Ticks = 60000 * 10 + 5, Interacting = 1 }, t0);
                    bool taken = PlayerStatsHandler.Evidenced(c, report) && report.ColonyAgeDays == 11;
                    var lone = new ServerClient(null, null, createListener: false);
                    lone.GetData<UserFile>(new UserFile { Username = u + "_x" });
                    KmhGameplayEvidence.Begin(lone, t0);
                    KmhGameplayEvidence.NoteSave(lone, null, new KmhGameplayEvidence.SaveClock { Ticks = 60000 * 10 + 5, Interacting = 1 }, t0);
                    bool saveAlone = !PlayerStatsHandler.Evidenced(lone, new ColonyReport { ColonyAgeDays = 5 });
                    KmhGameplayEvidence.Forget(lone);
                    bool wired = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.PlayerStats.PlayerStatsHandler", "OnColonyReport").Contains("Evidenced");
                    return (unverified && noSave && taken && saveAlone && wired,
                            $"unverified {unverified}, no save {noSave}, taken {taken} (age {report.ColonyAgeDays}), a seen save without a verified session refused {saveAlone}, wired {wired}");
                }
                finally { Global.KmhVerifiedPlayers.Forget(c); }
            });

            Check("leaderboards: a board carries its season, its source and each player's guild and online state", () =>
            {
                LeaderboardEngine.Inputs inputs = Players(("ann", 300), ("bea", 200));
                inputs.Online.Add("BEA");
                LeaderboardBoardDto b = LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), inputs);
                LeaderboardBoardDto k = LeaderboardEngine.Build(LeaderboardCatalog.Find("kills"), inputs);
                bool ok = b.Season == 4 && b.SeasonStartedUnix == 1790812800 && b.Source == LeaderboardSource.Verified
                       && k.Source == LeaderboardSource.Reported && b.Rows[0].Guild == "Ironclad" && !b.Rows[0].Online && b.Rows[1].Online
                       && b.Rows[0].Display == Util.SilverFmt.Format(300);
                return (ok, $"season {b.Season} from {b.SeasonStartedUnix}, kills source {k.Source}, online {b.Rows[1].Online}, display '{b.Rows[0].Display}'");
            });

            Check("leaderboards: values read as people say them - minutes under an hour, a day, points", () =>
            {
                LeaderboardCategory active = LeaderboardCatalog.Find("active"), age = LeaderboardCatalog.Find("colony-age"), eco = LeaderboardCatalog.Find("economy");
                string got = string.Join(" | ", active.Format(30), active.Format(2700), active.Format(5400), active.Format(360000),
                                          age.Format(1), age.Format(12), eco.Format(15554), LeaderboardCatalog.Find("contracts").Format(1),
                                          LeaderboardCatalog.Find(LeaderboardCatalog.GuildMembers).Format(4), LeaderboardCatalog.Find("worker-xp").Format(1200),
                                          LeaderboardCatalog.Find("streak").Format(28));
                var bare = LeaderboardCatalog.All.Where(c => c.Unit == LeaderboardUnit.Count && string.IsNullOrWhiteSpace(c.Noun)).Select(c => c.Key).ToList();
                return (got == "1 min | 45 min | 1.5 h | 100 h | 1 day | 12 days | 15,554 pts | 1 contract | 4 members | 1,200 XP | 28 in a row" && bare.Count == 0,
                        got + (bare.Count > 0 ? "; counts with no noun: " + string.Join(", ", bare) : ""));
            });

            Check("leaderboards: guilds rank by members and by treasury, each on its own board", () =>
            {
                var inputs = new LeaderboardEngine.Inputs();
                inputs.GuildRows.Add(new Guilds.GuildStore.GuildSummary { Name = "Many", MemberCount = 9, RankedMembers = 9, TreasurySilver = 10 });
                inputs.GuildRows.Add(new Guilds.GuildStore.GuildSummary { Name = "Rich", MemberCount = 2, RankedMembers = 2, TreasurySilver = 5000 });
                LeaderboardBoardDto m = LeaderboardEngine.Build(LeaderboardCatalog.Find(LeaderboardCatalog.GuildMembers), inputs);
                LeaderboardBoardDto t = LeaderboardEngine.Build(LeaderboardCatalog.Find(LeaderboardCatalog.GuildTreasury), inputs);
                return (m.Rows.Count == 2 && t.Rows.Count == 2 && m.Rows[0].Name == "Many" && t.Rows[0].Name == "Rich" && m.Scope == LeaderboardScope.Guild,
                        $"members {string.Join(",", m.Rows.Select(x => x.Name))}, treasury {string.Join(",", t.Rows.Select(x => x.Name))}");
            });

            Check("leaderboards: a frontier capture reaches the stats snapshot every board reads", () =>
            {
                string user = "selftest_lb_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                try
                {
                    PlayerStatsStore.BumpFrontierCaptures(user);
                    PlayerStatsStore.BumpFrontierCaptures(user);
                    PlayerLeaderboardEntry e = PlayerStatsStore.BuildSnapshot().Entries.FirstOrDefault(x => x.Username == user);
                    return (e != null && e.FrontierCaptures == 2, $"captures in the snapshot: {e?.FrontierCaptures.ToString() ?? "no row"}");
                }
                finally { PlayerStatsStore.RemoveUser(user); }
            });

            // A stored field the copy forgets never reaches any board; KmhSnapshotCopySelfTest checks Copy field by field.
            Check("leaderboards: every stat the store keeps is copied into the snapshot", () =>
            {
                bool viaCopy = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.PlayerStats.PlayerStatsStore", "BuildSnapshot").Contains("Copy");
                return (viaCopy, viaCopy ? "BuildSnapshot copies through PlayerStatsStore.Copy" : "BuildSnapshot no longer copies through Copy");
            });

            Check("leaderboard image: names are text, never markup, and the image stays valid XML", () =>
            {
                LeaderboardEngine.Inputs inputs = Players(("<script>alert(1)</script>", 500), ("a&b \"q\" 'x'", 400), ("emoji 🛰️ \uD800 end", 300));
                string svg = LeaderboardSvg.Render(LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), inputs), new LeaderboardSvg.Options());
                XDocument.Parse(svg);
                bool ok = !svg.Contains("<script") && svg.Contains("&lt;script&gt;") && svg.Contains("a&amp;b") && svg.Contains("🛰");
                return (ok, $"{svg.Length} chars");
            });

            Check("leaderboard image: a long name is cut with an ellipsis to fit its column", () =>
            {
                string name = "Commander " + new string('W', 80);
                string fit = LeaderboardSvg.Fit(name, 300, 22, true);
                return (fit.EndsWith("…") && LeaderboardSvg.Width(fit, 22, true) <= 300 && fit.Length < name.Length, fit);
            });

            Check("leaderboard image: the same board gives the same bytes, and a changed value changes them", () =>
            {
                var o = new LeaderboardSvg.Options { ServerName = "KMH | Test" };
                string a = LeaderboardSvg.Render(LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), Players(("ann", 300), ("bea", 200))), o);
                string b = LeaderboardSvg.Render(LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), Players(("ann", 300), ("bea", 200))), o);
                string c = LeaderboardSvg.Render(LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), Players(("ann", 300), ("bea", 250))), o);
                return (a == b && a != c, $"{a.Length} chars");
            });

            Check("leaderboard image: wide and compact both draw the podium and every listed row, and an empty board says so", () =>
            {
                var rows = Enumerable.Range(1, 12).Select(i => ($"player{i:00}", (long)(1000 - i))).ToArray();
                LeaderboardBoardDto board = LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), Players(rows));
                string wide = LeaderboardSvg.Render(board, new LeaderboardSvg.Options { MaxRows = 10 });
                string compact = LeaderboardSvg.Render(board, new LeaderboardSvg.Options { MaxRows = 10, Width = LeaderboardSvg.CompactWidth });
                string empty = LeaderboardSvg.Render(LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), Players()), new LeaderboardSvg.Options());
                bool ok = wide.Contains(">player01<") && wide.Contains(">player10<") && !wide.Contains(">player11<")
                       && compact.Contains(">player10<") && compact.Contains("width=\"640\"") && empty.Contains("No rankings yet");
                XDocument.Parse(compact); XDocument.Parse(empty);
                return (ok, $"wide {wide.Length}, compact {compact.Length}, empty {empty.Length} chars");
            });

            // Global draws a server's page image itself from the rows it stored; its copy of this renderer must give these
            // bytes too (KmhGlobal.Tests LeaderboardTests.ImageVector), or the website and Discord show different pictures.
            LeaderboardBoardDto VectorBoard() => new LeaderboardBoardDto
            {
                Key = "trade", Title = "Trade earnings", Group = "Trade", Unit = "silver", Scope = "player", Source = "verified",
                Description = "Silver earned from marketplace and auction sales.", Total = 4, Season = 3,
                SeasonStartedUnix = 1_790_812_800, GeneratedUnix = 1_792_000_000,
                Rows = new List<LeaderboardRowDto>
                {
                    new LeaderboardRowDto { Rank = 1, Name = "Ann", Guild = "Ironclad", Value = 3000, Display = "$3,000", Online = true },
                    new LeaderboardRowDto { Rank = 2, Name = "Bea <&>", Colony = "Dusk Hold", Value = 2000, Display = "$2,000" },
                    new LeaderboardRowDto { Rank = 2, Name = "Cal", Guild = "Ironclad", Value = 2000, Display = "$2,000" },
                    new LeaderboardRowDto { Rank = 4, Name = "Dee", Value = 100, Display = "$100" },
                },
            };
            var vectorOptions = new LeaderboardSvg.Options { ServerName = "KMH | Vector", Link = "example.org/servers/x/leaderboards/trade" };

            Check("leaderboard image: Global's copy of the renderer draws the same bytes as this one", () =>
            {
                string svg = LeaderboardSvg.Render(VectorBoard(), vectorOptions);
                string hash = Sha256Hex(System.Text.Encoding.UTF8.GetBytes(svg));
                return (hash == ImageVector, hash);
            });

            // The PNG this server posts to Discord; KmhGlobal.Tests LeaderboardTests.ImagePngVector pins the same bytes.
            Check("leaderboard image: the PNG this server draws for Discord is byte for byte the one Global draws", () =>
            {
                byte[] png = LeaderboardPng.Render(VectorBoard(), vectorOptions);
                string hash = Sha256Hex(png);
                return (hash == ImagePngVector && png.Length > 1024, $"{hash} ({png.Length} bytes)");
            });

            Check("leaderboards to Global: off by default, sent only on the owner's switch, never by a federation-only identity", () =>
            {
                const string hex = "5e1f5e1f5e1f5e1f5e1f5e1f5e1f5e1f";
                string path = "/api/v1/servers/" + hex + "/leaderboards";
                Global.GlobalConfig hadCfg = Global.GlobalConfig.ApplyForTest(new Global.GlobalConfig { Enabled = true });
                Global.GlobalSetupState hadState = Global.GlobalSetupState.ApplyForTest(new Global.GlobalSetupState());
                string hadId = KmhServerIdentity.Id;
                Persistence.KmhDataMeta.SetInstanceIdForTest(hex);
                try
                {
                    Global.GlobalSetupState.Current_.Current = Global.SetupStage.Registered;
                    bool byDefault = new Global.GlobalConfig().PublishLeaderboards;
                    bool off = Global.KmhGlobalDisclosure.MayPublish(path, out string whyOff);
                    // Off still withdraws what Global shows: an empty set may leave, a set with a board may not.
                    var full = new Global.LeaderboardPublishBody();
                    full.Boards.Add(new Global.LeaderboardPublishBoard { Key = "trade" });
                    bool withdraw = Global.KmhGlobalDisclosure.MayPublish(path, new Global.LeaderboardPublishBody(), out _);
                    bool fullOff = Global.KmhGlobalDisclosure.MayPublish(path, full, out _);
                    Global.GlobalConfig.Current.PublishLeaderboards = true;
                    bool on = Global.KmhGlobalDisclosure.MayPublish(path, out _);
                    bool modsStill = Global.KmhGlobalDisclosure.MayPublish("/api/v1/servers/" + hex + "/mod-profile", out _);
                    Global.GlobalConfig.ApplyForTest(new Global.GlobalConfig { Enabled = false, BackendIdentity = true, PublishLeaderboards = true });
                    Global.GlobalSetupState.ApplyForTest(new Global.GlobalSetupState { BackendRegistered = true });
                    bool backend = Global.KmhGlobalDisclosure.MayPublish(path, out _);
                    bool backendWithdraw = Global.KmhGlobalDisclosure.MayPublish(path, new Global.LeaderboardPublishBody(), out _);
                    bool ok = !byDefault && !off && whyOff.Contains("PublishLeaderboards") && withdraw && !fullOff && on && modsStill && !backend && !backendWithdraw;
                    return (ok, $"default={byDefault} off={off} ({whyOff}) withdraw={withdraw} full-while-off={fullOff} on={on} mod-profile={modsStill} backend={backend} backend-withdraw={backendWithdraw}");
                }
                finally { Persistence.KmhDataMeta.SetInstanceIdForTest(hadId); Global.GlobalConfig.ApplyForTest(hadCfg); Global.GlobalSetupState.ApplyForTest(hadState); }
            });

            Check("leaderboards to Global: the body carries exactly the names Global reads", () =>
            {
                string got = string.Join(",", Global.KmhGlobalDisclosure.Fields(typeof(Global.LeaderboardPublishBody)));
                const string want = "boards.description,boards.group,boards.key,boards.rows.colony,boards.rows.display,boards.rows.guild,"
                                  + "boards.rows.name,boards.rows.online,boards.rows.rank,boards.rows.value,boards.scope,boards.source,"
                                  + "boards.title,boards.total,boards.unit,generated_utc,generation,issued_at,nonce,season,season_started_utc,server_id";
                return (got == want, got);
            });

            Check("leaderboards to Global: at most 100 rows a board, names cleaned and cut to 64, ranks untouched", () =>
            {
                LeaderboardBoardDto big = LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"),
                    Players(Enumerable.Range(1, 150).Select(i => (i == 1 ? "A" + (char)1 + new string('x', 90) : "p" + i, (long)(1000 - i))).ToArray()));
                LeaderboardBoardDto weird = LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), Players(("" + (char)2 + (char)0x2028, 50)));
                Global.LeaderboardPublishBody body = Global.KmhGlobalService.BuildLeaderboards(new List<LeaderboardBoardDto> { big, weird }, 4, 1, 2);
                var rows = body.Boards[0].Rows;
                bool ok = rows.Count == 100 && body.Boards[0].Total == 150 && rows[0].Name.Length == 64 && !rows[0].Name.Contains((char)1)
                       && rows[99].Rank == 100 && body.Boards[1].Rows[0].Name == "(unnamed)";
                return (ok, $"rows {rows.Count}/{body.Boards[0].Total}, first name {rows[0].Name.Length} chars, last rank {rows[99].Rank}, odd name '{body.Boards[1].Rows[0].Name}'");
            });

            Check("leaderboards to Global: the same ranking built twice is one publication; a changed value is another", () =>
            {
                var b1 = Global.KmhGlobalService.BuildLeaderboards(new List<LeaderboardBoardDto> { LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), Players(("ann", 300))) }, 4, 1, 100);
                var b2 = Global.KmhGlobalService.BuildLeaderboards(new List<LeaderboardBoardDto> { LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), Players(("ann", 300))) }, 4, 1, 999);
                var b3 = Global.KmhGlobalService.BuildLeaderboards(new List<LeaderboardBoardDto> { LeaderboardEngine.Build(LeaderboardCatalog.Find("trade"), Players(("ann", 301))) }, 4, 1, 100);
                string k1 = Global.KmhGlobalService.BoardsKey(b1), k2 = Global.KmhGlobalService.BoardsKey(b2), k3 = Global.KmhGlobalService.BoardsKey(b3);
                return (k1 == k2 && k1 != k3, $"{k1.Substring(0, 8)} {k2.Substring(0, 8)} {k3.Substring(0, 8)}");
            });

            // KmhGlobal.Tests CanonicalVectorTests pins the same hash: both sides must sign these bytes for this body.
            Check("leaderboards to Global: the signed bytes are the ones Global verifies", () =>
            {
                var body = new Global.LeaderboardPublishBody
                {
                    ServerId = "0123456789abcdef0123456789abcdef", IssuedAtUnix = 1_792_000_000, Nonce = "ffffffffffffffffffffffffffffffff",
                    Generation = 2, Season = 3, SeasonStartedUnix = 1_790_812_800, GeneratedUnix = 1_791_999_990,
                    Boards = new List<Global.LeaderboardPublishBoard>
                    {
                        new Global.LeaderboardPublishBoard
                        {
                            Key = "trade", Title = "Trade earnings", Group = "Trade", Unit = "silver", Scope = "player", Source = "verified",
                            Description = "Silver earned: über alles", Total = 2,
                            Rows = new List<Global.LeaderboardPublishRow>
                            {
                                new Global.LeaderboardPublishRow { Rank = 1, Name = "Ann", Guild = "Ironclad", Value = 3000, Display = "$3,000", Online = true },
                                new Global.LeaderboardPublishRow { Rank = 2, Name = "Bea:2\n", Colony = "Dusk", Value = 2000, Display = "$2,000" },
                            },
                        },
                    },
                };
                string hash = Sha256Hex(body.Canonical());
                return (hash == CanonicalVector, hash);
            });

            Check("leaderboards to Global: the disclosure says when standings go and that they name players", () =>
            {
                Global.GlobalConfig hadCfg = Global.GlobalConfig.ApplyForTest(new Global.GlobalConfig { Enabled = true, PublishLeaderboards = true });
                try
                {
                    var lines = new List<string>();
                    Global.KmhGlobalDisclosure.Describe(lines.Add);
                    string all = string.Join("\n", lines);
                    bool ok = all.Contains("Global.PublishLeaderboards is on") && all.Contains("boards.rows.name") && all.Contains("Leaderboards name the players")
                           && !all.Contains("player names, save files");
                    return (ok, ok ? $"{lines.Count} lines" : all.Substring(Math.Max(0, all.IndexOf("PublishLeaderboards", StringComparison.Ordinal) - 40)).Substring(0, 200));
                }
                finally { Global.GlobalConfig.ApplyForTest(hadCfg); }
            });

            Check("leaderboards in the game: what clients are sent drops a banned player's stats, colonists and reputation", () =>
            {
                Func<string, bool> banned = n => n == "cheat";
                var stats = new PlayerStats.Dto.PlayerStatsSnapshot { Entries = new List<PlayerLeaderboardEntry>
                    { new PlayerLeaderboardEntry { Username = "ann" }, new PlayerLeaderboardEntry { Username = "cheat" }, null } };
                var roster = new PlayerStats.Dto.ColonistRosterSnapshot();
                roster.Colonists.Add(new PlayerStats.Dto.ColonistEntry { Owner = "cheat", Name = "Rex" });
                roster.Colonists.Add(new PlayerStats.Dto.ColonistEntry { Owner = "ann", Name = "Bo" });
                var rep = new Reputation.Dto.ReputationSnapshot();
                rep.Entries.Add(new Reputation.Dto.ReputationEntryDto { Username = "cheat", Score = 40 });
                rep.Entries.Add(new Reputation.Dto.ReputationEntryDto { Username = "ann", Score = 10 });
                LeaderboardEngine.ForClients(stats, banned); LeaderboardEngine.ForClients(roster, banned); LeaderboardEngine.ForClients(rep, banned);
                string got = string.Join(",", stats.Entries.Select(e => e.Username)) + "|" + string.Join(",", roster.Colonists.Select(x => x.Owner))
                           + "|" + string.Join(",", rep.Entries.Select(x => x.Username));
                return (got == "ann|ann|ann" && !LeaderboardEngine.BannedNow()(""), got);
            });

            Check("leaderboards on Discord: the engine's board - a tie shares gold, a banned player and a zero are absent", () =>
            {
                LeaderboardEngine.Inputs inputs = Players(("ann", 300), ("bea", 300), ("cal", 0), ("cheat", 900), ("dee", 100));
                inputs.Hidden = n => n == "cheat";
                LeaderboardBoardDto board = LeaderboardEngine.Build(LeaderboardCatalog.Find(Discord.DiscordLeaderboardBuilder.NormalizeSort("sales")), inputs);
                Kmh.Discord.Wire.KmhEmbedSpec e = Discord.DiscordLeaderboardBuilder.Rows(board, 10, inputs);
                string d = e?.Description ?? "";
                bool ok = d.Contains("🥇 **ann**") && d.Contains("🥇 **bea**") && d.Contains("🥉 **dee**")
                       && !d.Contains("**cal**") && !d.Contains("cheat") && !d.Contains("website")
                       && e.Title.Contains("Trade earnings") && e.Footer.StartsWith("Measured by this server", StringComparison.Ordinal)
                       && e.Footer.Contains("3 ranked");
                return (ok, (e?.Title ?? "null") + " | " + d.Replace("\n", " / ") + " | " + e?.Footer);
            });

            Check("leaderboards on Discord: the bot's old sort words land on their boards, and every board key is one", () =>
            {
                string P(string s) => Discord.DiscordLeaderboardBuilder.NormalizeSort(s);
                string G(string s) => Discord.DiscordLeaderboardBuilder.NormalizeGuildSort(s);
                bool ok = P("wealth") == "colony-wealth" && P("sales") == "trade" && P("quests") == "contracts" && P("xp") == "worker-xp"
                       && P("time") == "active" && P("rep") == LeaderboardCatalog.Reputation && P(" TRADE ") == "trade" && P("vault") == "vault"
                       && G("vault") == LeaderboardCatalog.GuildTreasury && G("members") == LeaderboardCatalog.GuildMembers && G("nonsense") == LeaderboardCatalog.GuildMembers
                       && Discord.DiscordLeaderboardBuilder.SupportedSorts.Length + Discord.DiscordLeaderboardBuilder.SupportedGuildSorts.Length == LeaderboardCatalog.All.Count;
                return (ok, $"wealth->{P("wealth")} vault->{P("vault")}/{G("vault")}");
            });

            Check("leaderboards on Discord: the automatic post opens on the first board anyone is on, as the website does", () =>
            {
                LeaderboardEngine.Inputs inputs = Players(("ann", 300));
                string first = Discord.DiscordLeaderboardBuilder.PostedSort(inputs);
                inputs.Players[0].EconomyScore = 50;
                string second = Discord.DiscordLeaderboardBuilder.PostedSort(inputs);
                return (first == "trade" && second == "economy", first + " then " + second);
            });

            Check("leaderboards on Discord: the website is linked only where Global named a page, and only on Global's own site", () =>
            {
                string From(string json) => Global.KmhGlobalService.PageFrom("https://global.example.org", Newtonsoft.Json.Linq.JObject.Parse(json));
                bool parsed = From("{\"page\":\"/servers/0a1b2c/leaderboards\"}") == "https://global.example.org/servers/0a1b2c/leaderboards"
                           && From("{\"page\":\"https://evil.example/servers/x/leaderboards\"}") == ""
                           && From("{\"page\":\"/servers/x/leaderboards?next=//evil.example\"}") == ""
                           && From("{\"page\":\"/servers/../leaderboards\"}") == ""
                           && From("{\"page\":5}") == "" && From("{}") == ""
                           && Global.KmhGlobalService.PageFrom("javascript:alert(1)", Newtonsoft.Json.Linq.JObject.Parse("{\"page\":\"/servers/x/leaderboards\"}")) == "";
                const string page = "https://global.example.org/servers/0a1b2c/leaderboards";
                var on = new Global.GlobalConfig { Enabled = true, PublishLeaderboards = true };
                bool gated = Global.KmhGlobalService.PageFor(on, false, page, "trade") == page + "/trade"
                          && Global.KmhGlobalService.PageFor(new Global.GlobalConfig { Enabled = true, PublishLeaderboards = false }, false, page, "trade") == ""
                          && Global.KmhGlobalService.PageFor(on, true, page, "trade") == ""
                          && Global.KmhGlobalService.PageFor(on, false, "", "trade") == "";
                var at = new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc);
                string linked = Discord.DiscordLeaderboardPoster.LiveLine("Trade earnings", 15, at.AddHours(12), at, page + "/trade");
                string unlinked = Discord.DiscordLeaderboardPoster.LiveLine("Trade earnings", 15, at.AddHours(12), at, "");
                bool lined = linked.EndsWith(" · [full standings](<" + page + "/trade>)", StringComparison.Ordinal)
                          && !unlinked.Contains("full standings") && !unlinked.Contains("](");
                var tick = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordLeaderboardPoster", "TickAsync");
                var command = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordLeaderboardPoster", "CommandLine");
                bool posted = tick.Contains("LiveLine") && tick.Contains("Page") && command.Contains("Page");
                return (parsed && gated && lined && posted, $"parsed={parsed} gated={gated} liveLineLinks={lined} postPassesPage={posted} | {linked}");
            });

            Check("leaderboards on Discord: a player's card ranks from the same boards, and a banned player has none", () =>
            {
                LeaderboardEngine.Inputs inputs = Players(("ann", 300), ("bea", 300), ("cheat", 900));
                inputs.Hidden = n => n == "cheat";
                Kmh.Discord.Wire.KmhEmbedSpec card = Discord.DiscordLeaderboardBuilder.BuildPlayerCard("bea", inputs, out _);
                string fields = card == null ? "" : string.Join("\n", card.Fields.Select(f => f.Value));
                Kmh.Discord.Wire.KmhEmbedSpec banned = Discord.DiscordLeaderboardBuilder.BuildPlayerCard("cheat", inputs, out List<string> m);
                bool ok = fields.Contains("Sales " + LeaderboardCatalog.Find("trade").Format(300) + " (#1)")
                       && fields.Contains("Kills " + LeaderboardCatalog.Find("kills").Format(0) + " (unranked)")
                       && card.Footer.StartsWith("Ranked against 2 players", StringComparison.Ordinal)
                       && banned == null && m == null;
                return (ok, fields.Replace("\n", " / "));
            });

            ColonistsAndSeasons(Check);
            return r;
        }

        private static void ColonistsAndSeasons(Action<string, Func<(bool ok, string detail)>> Check)
        {
            ColonistEntry C(string name, int kills, int days) => new ColonistEntry { Name = name, Kills = kills, Days = days };
            string Names(List<ColonistEntry> l) => string.Join(",", l.Select(c => c.Name));

            Check("colonist memorial: one gone from the roster as the save's deaths rise is remembered; more gone than died is no one", () =>
            {
                var before = new PlayerStatsStore.RosterState { SaveId = "s1", PawnsLost = 2, Colonists = { C("Ada", 9, 40), C("Bo", 3, 20), C("Cy", 1, 5) } };
                string died = Names(PlayerStatsStore.FallenBetween(before, "s1", 3, new List<ColonistEntry> { C("Ada", 10, 41), C("Cy", 1, 6) }));
                string unsure = Names(PlayerStatsStore.FallenBetween(before, "s1", 3, new List<ColonistEntry> { C("Ada", 10, 41) }));
                string otherSave = Names(PlayerStatsStore.FallenBetween(before, "s2", 3, new List<ColonistEntry> { C("Ada", 10, 41), C("Cy", 1, 6) }));
                string noDeath = Names(PlayerStatsStore.FallenBetween(before, "s1", 2, new List<ColonistEntry> { C("Ada", 10, 41), C("Cy", 1, 6) }));
                bool ok = died == "Bo" && unsure == "" && otherSave == "" && noDeath == "";
                return (ok, $"died='{died}' unsure='{unsure}' otherSave='{otherSave}' noDeath='{noDeath}'");
            });

            Check("colonist memorial: a colonist outranked out of a full top ten is not counted dead when someone else died", () =>
            {
                var before = new PlayerStatsStore.RosterState { SaveId = "s1", PawnsLost = 0 };
                for (int i = 0; i < 10; i++) before.Colonists.Add(C("P" + i, 10 - i, 30));
                var now = new List<ColonistEntry>();
                for (int i = 0; i < 9; i++) now.Add(C("P" + i, 10 - i, 31));
                now.Add(C("Recruit", 5, 2));
                string outranked = Names(PlayerStatsStore.FallenBetween(before, "s1", 1, now));
                var withoutTop = new List<ColonistEntry>();
                for (int i = 1; i < 10; i++) withoutTop.Add(C("P" + i, 10 - i, 31));
                withoutTop.Add(C("Recruit", 0, 2));
                string died = Names(PlayerStatsStore.FallenBetween(before, "s1", 1, withoutTop));
                return (outranked == "" && died == "P0", $"outranked='{outranked}' died='{died}'");
            });

            Check("colonist memorial: a report stores the fallen with their last stats, and a later roster naming them takes it back", () =>
            {
                string user = "memorial-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                try
                {
                    ColonyReport Report(int lost, params ColonistEntry[] roster)
                        => new ColonyReport { SaveId = "save-a", ColonyName = "Dusk", ColonyAgeDays = 40, PawnsLost = lost, Roster = roster.ToList() };
                    FallenColonistEntry Mine() => PlayerStatsStore.BuildColonistRoster().Fallen.FirstOrDefault(f => f.Colonist.Owner == user);
                    PlayerStatsStore.ApplyColonyReport(user, Report(0, C("Ada", 4, 10), C("Bo", 2, 8)));
                    PlayerStatsStore.ApplyColonyReport(user, Report(1, C("Ada", 5, 11)));
                    FallenColonistEntry bo = Mine();
                    bool stored = bo != null && bo.Colonist.Name == "Bo" && bo.Colonist.Kills == 2 && bo.Colonist.Colony == "Dusk" && bo.ColonyDay == 40 && bo.DiedUtcTicks > 0;
                    PlayerStatsStore.ApplyColonyReport(user, Report(1, C("Ada", 5, 11), C("Bo", 2, 9)));
                    bool back = Mine() == null;
                    return (stored && back, $"stored={stored} ({bo?.Colonist?.Name} {bo?.Colonist?.Kills} kills) takenBack={back}");
                }
                finally { PlayerStatsStore.RemoveUser(user); }
            });

            // The colonist file holds every player's card, roster and fallen, and the save job rewrites it whole when marked.
            Check("colonist file: a report repeating the last one does not mark it; a new card, roster or death does", () =>
            {
                string user = "colfile-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                try
                {
                    ColonyReport Report(int lost, int health, params ColonistEntry[] roster) => new ColonyReport
                    {
                        SaveId = "save-c", ColonyName = "Vale", ColonyAgeDays = 12, PawnsLost = lost, Roster = roster.ToList(),
                        Colonist = new ColonistProfile { Name = "Ada", HealthPct = health },
                    };
                    bool first = PlayerStatsStore.ApplyColonyReportChanged(user, Report(0, 90, C("Ada", 4, 10), C("Bo", 2, 8)));
                    long pendingBefore = PlayerStatsStore.PendingWrites.Colonists;
                    bool repeat = PlayerStatsStore.ApplyColonyReportChanged(user, Report(0, 90, C("Ada", 4, 10), C("Bo", 2, 8)));
                    // The save job can only lower the count, so a repeat that marked the file shows as a rise.
                    bool unmarked = PlayerStatsStore.PendingWrites.Colonists <= pendingBefore;
                    bool card = PlayerStatsStore.ApplyColonyReportChanged(user, Report(0, 70, C("Ada", 4, 10), C("Bo", 2, 8)));
                    bool roster = PlayerStatsStore.ApplyColonyReportChanged(user, Report(0, 70, C("Ada", 5, 10), C("Bo", 2, 8)));
                    bool death = PlayerStatsStore.ApplyColonyReportChanged(user, Report(1, 70, C("Ada", 5, 10)));
                    bool fell = PlayerStatsStore.BuildColonistRoster().Fallen.Any(f => f.Colonist.Owner == user && f.Colonist.Name == "Bo");
                    bool after = PlayerStatsStore.ApplyColonyReportChanged(user, Report(1, 70, C("Ada", 5, 10)));
                    bool ok = first && !repeat && unmarked && card && roster && death && fell && !after;
                    return (ok, $"first={first} repeat={repeat} repeatLeftFileUnmarked={unmarked} card={card} roster={roster} death={death} (fell={fell}) repeatAfterDeath={after}");
                }
                finally { PlayerStatsStore.RemoveUser(user); }
            });

            // Nicknames repeat and change; the pawn id does neither, and older clients that send none still match by name.
            Check("colonist memorial: with pawn ids a rename is not a death, and a recruit sharing a fallen colonist's nickname does not erase them", () =>
            {
                string user = "memorial-id-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                try
                {
                    ColonistEntry P(string id, string name, int kills, int days) => new ColonistEntry { Id = id, Name = name, Kills = kills, Days = days };
                    ColonyReport Report(int lost, params ColonistEntry[] roster)
                        => new ColonyReport { SaveId = "save-b", ColonyName = "Dawn", ColonyAgeDays = 50, PawnsLost = lost, Roster = roster.ToList() };
                    List<FallenColonistEntry> Mine() => PlayerStatsStore.BuildColonistRoster().Fallen.Where(f => f.Colonist.Owner == user).ToList();
                    PlayerStatsStore.ApplyColonyReport(user, Report(0, P("Human1", "Ada", 4, 10), P("Human2", "Bo", 2, 8)));
                    // Renamed while a pawn off the roster died.
                    PlayerStatsStore.ApplyColonyReport(user, Report(1, P("Human1", "Ace", 5, 11), P("Human2", "Bo", 2, 9)));
                    bool renameNotDead = Mine().Count == 0;
                    PlayerStatsStore.ApplyColonyReport(user, Report(2, P("Human1", "Ace", 5, 12)));
                    bool boFell = Mine().Count == 1 && Mine()[0].Colonist.Id == "Human2";
                    PlayerStatsStore.ApplyColonyReport(user, Report(2, P("Human1", "Ace", 5, 12), P("Human9", "Bo", 0, 1)));
                    bool keptForRecruit = Mine().Count == 1 && Mine()[0].Colonist.Id == "Human2";
                    PlayerStatsStore.ApplyColonyReport(user, Report(2, P("Human1", "Ace", 5, 12), P("Human9", "Bo", 0, 1), P("Human2", "Bo", 2, 10)));
                    bool takenBack = Mine().Count == 0;
                    bool ok = renameNotDead && boFell && keptForRecruit && takenBack;
                    return (ok, $"renameNotDead={renameNotDead} boFell={boFell} keptWhenRecruitTookName={keptForRecruit} takenBackByOwnId={takenBack}");
                }
                finally { PlayerStatsStore.RemoveUser(user); }
            });

            Check("colonist rosters persist: rosters and the memorial survive the real save and load; an older Colonists.json loads empty", () =>
            {
                var colonists = new Dictionary<string, ColonistProfile>(StringComparer.OrdinalIgnoreCase) { ["ann"] = new ColonistProfile { Name = "Ada" } };
                var rosters = new Dictionary<string, PlayerStatsStore.RosterState>(StringComparer.OrdinalIgnoreCase)
                { ["ann"] = new PlayerStatsStore.RosterState { SaveId = "s9", PawnsLost = 4, Colonists = { new ColonistEntry { Id = "Human7", Name = "Ada", Kills = 7, Days = 30 } } } };
                var fallen = new List<PlayerStatsStore.FallenRecord>
                { new PlayerStatsStore.FallenRecord { Username = "ann", SaveId = "s9", ColonyDay = 30, DiedUtcTicks = 5, Colonist = new ColonistEntry { Id = "Human8", Name = "Bo", Kills = 3, Days = 12 } } };
                string json = Persistence.JsonFileStore.ToJson(PlayerStatsStore.CaptureFrom(colonists, rosters, fallen));

                var c2 = new Dictionary<string, ColonistProfile>(StringComparer.OrdinalIgnoreCase);
                var r2 = new Dictionary<string, PlayerStatsStore.RosterState>(StringComparer.OrdinalIgnoreCase);
                var f2 = new List<PlayerStatsStore.FallenRecord>();
                PlayerStatsStore.InstallInto(Persistence.JsonFileStore.FromJson<PlayerStatsStore.ColonistState>(json), c2, r2, f2);
                bool kept = c2.ContainsKey("ANN") && r2.TryGetValue("ANN", out PlayerStatsStore.RosterState got)
                         && got.SaveId == "s9" && got.PawnsLost == 4 && Names(got.Colonists) == "Ada" && got.Colonists[0].Kills == 7
                         && got.Colonists[0].Id == "Human7" && f2.Count == 1 && f2[0].Colonist.Name == "Bo" && f2[0].Colonist.Id == "Human8"
                         && f2[0].ColonyDay == 30;

                var c3 = new Dictionary<string, ColonistProfile>(StringComparer.OrdinalIgnoreCase);
                var r3 = new Dictionary<string, PlayerStatsStore.RosterState>(StringComparer.OrdinalIgnoreCase) { ["stale"] = new PlayerStatsStore.RosterState() };
                var f3 = new List<PlayerStatsStore.FallenRecord> { new PlayerStatsStore.FallenRecord() };
                PlayerStatsStore.InstallInto(Persistence.JsonFileStore.FromJson<PlayerStatsStore.ColonistState>("{\"Colonists\":{\"ann\":{\"name\":\"Ada\"}}}"), c3, r3, f3);
                bool old = c3.Count == 1 && r3.Count == 0 && f3.Count == 0;

                var c4 = new Dictionary<string, ColonistProfile>(StringComparer.OrdinalIgnoreCase);
                PlayerStatsStore.InstallInto(Persistence.JsonFileStore.FromJson<PlayerStatsStore.ColonistState>(
                    "{\"Colonists\":{\"ann\":{\"name\":\"Ada\",\"skills\":null,\"capacities\":null}}}"),
                    c4, new Dictionary<string, PlayerStatsStore.RosterState>(), new List<PlayerStatsStore.FallenRecord>());
                bool lists = c4.TryGetValue("ann", out ColonistProfile p4) && p4.Skills != null && p4.Capacities != null;
                return (kept && old && lists, $"kept={kept} oldFile={old} nullListsNormalised={lists} ({json.Length} chars)");
            });

            Check("colonist records: a simulated player's colonists and fallen are never sent, whatever the file says; at most 100 fallen go out", () =>
            {
                string person = "selftest_cr_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                long at = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Global.KmhKnownIdentities.Learn(person, "selftest-global-" + person, at);
                Global.KmhKnownIdentities.NotePlayed(person, at);
                string Owners(bool exclude)
                {
                    var file = new Simulation.SimulatedAccountsFile { ExcludeFromRankings = exclude, Accounts = new List<string> { "sim_ada" } };
                    using (Simulation.SimulatedAccounts.UseForTest(file))
                    {
                        var s = new ColonistRosterSnapshot();
                        s.Colonists.Add(new ColonistEntry { Owner = "sim_ada", Name = "Rex" });
                        s.Colonists.Add(new ColonistEntry { Owner = person, Name = "Bo" });
                        s.Fallen.Add(new FallenColonistEntry { Colonist = new ColonistEntry { Owner = "sim_ada", Name = "Old" } });
                        s.Fallen.Add(new FallenColonistEntry { Colonist = new ColonistEntry { Owner = person, Name = "Cy" } });
                        PlayerStatsHandler.ColonistRosterForClients(s);
                        return string.Join(",", s.Colonists.Select(c => c.Owner)) + "|" + string.Join(",", s.Fallen.Select(f => f.Colonist.Owner));
                    }
                }
                var many = new ColonistRosterSnapshot();
                for (int i = 0; i < 150; i++) many.Fallen.Add(new FallenColonistEntry { Colonist = new ColonistEntry { Owner = person, Name = "F" + i } });
                PlayerStatsHandler.ColonistRosterForClients(many);
                string off = Owners(true), on = Owners(false);
                bool ok = off == person + "|" + person && on == off && many.Fallen.Count == PlayerStatsHandler.MaxFallenSent
                       && many.Fallen[0].Colonist.Name == "F0";
                return (ok, $"file excludes {off}; file asks to rank {on}; fallen sent {many.Fallen.Count}");
            });

            Check("season archive: no record goes to a hidden player or an all-simulated guild, they do once ranked, and no blended 'Top Player'", () =>
            {
                var players = new List<PlayerLeaderboardEntry>
                {
                    new PlayerLeaderboardEntry { Username = "ann", Wealth = 100, Kills = 2 },
                    new PlayerLeaderboardEntry { Username = "sim_ada", Wealth = 900, Kills = 50 },
                };
                var reps = new List<Reputation.Dto.ReputationEntryDto>
                { new Reputation.Dto.ReputationEntryDto { Username = "sim_ada", Score = 80 }, new Reputation.Dto.ReputationEntryDto { Username = "ann", Score = 5 } };
                var cols = new List<ColonistEntry> { new ColonistEntry { Owner = "sim_ada", Name = "Rex", Kills = 30 }, new ColonistEntry { Owner = "ann", Name = "Bo", Kills = 1 } };
                var guilds = new List<Guilds.GuildStore.GuildSummary>
                {
                    new Guilds.GuildStore.GuildSummary { Name = "Bots", MemberCount = 9, TreasurySilver = 9000, AllSimulated = true },
                    new Guilds.GuildStore.GuildSummary { Name = "Iron", MemberCount = 2, TreasurySilver = 10, RankedMembers = 2 },
                    // Eight names of one verified account, and a guild nobody verified: the boards rank neither above Iron.
                    new Guilds.GuildStore.GuildSummary { Name = "Alts", MemberCount = 8, TreasurySilver = 5, RankedMembers = 1 },
                    new Guilds.GuildStore.GuildSummary { Name = "Ghosts", MemberCount = 5, TreasurySilver = 99999 },
                };
                var vaults = new List<(string, long, bool)> { ("_personal:sim_ada", 5000, false), ("_personal:ann", 50, false) };
                string Leaders(bool unranked) => string.Join(", ", Seasons.SeasonStore.LeadersFrom(players, reps, cols, guilds, vaults,
                    n => unranked && n == "sim_ada", unranked).Select(x => x.Category + "=" + x.Holder));
                string off = Leaders(true), on = Leaders(false);
                List<string> calls = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Seasons.SeasonStore", "BuildCurrentLeaders");
                bool wired = calls.Contains("HiddenNow") && calls.Contains("get_ExcludesFromRankings");
                bool ok = !off.Contains("sim_ada") && !off.Contains("Bots") && off.Contains("Richest Colony=ann") && off.Contains("Deadliest Colonist=Bo (ann)")
                       && off.Contains("Top Banker=ann") && on.Contains("Deadliest Colonist=Rex (sim_ada)") && on.Contains("Top Guild=Bots")
                       && on.Contains("Top Banker=sim_ada") && !off.Contains("Top Player") && !on.Contains("Top Player") && wired
                       && off.Contains("Top Guild=Iron") && off.Contains("Highest Treasury=Iron") && !off.Contains("Ghosts") && !off.Contains("Alts");
                return (ok, $"wired={wired}; unranked: {off} | ranked: {on}");
            });

            Check("player stats: a list asked for again within a minute, or unchanged, is not resent; a changed one is, and a quiet one each ten minutes", () =>
            {
                long t0 = new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc).Ticks;
                long At(int s) => t0 + TimeSpan.FromSeconds(s).Ticks;
                int built = 0;
                Func<string> Hash(string h) => () => { built++; return h; };
                bool first = PlayerStatsHandler.ShouldReply(null, 0, At(0), Hash("a"), out string h1) && h1 == "a";
                bool soon = !PlayerStatsHandler.ShouldReply("a", At(0), At(12), Hash("b"), out _);
                int builtSoon = built;
                bool same = !PlayerStatsHandler.ShouldReply("a", At(0), At(61), Hash("a"), out _);
                bool changed = PlayerStatsHandler.ShouldReply("a", At(0), At(61), Hash("b"), out string h2) && h2 == "b";
                bool clockBack = PlayerStatsHandler.ShouldReply("a", At(100), At(0), Hash("a"), out _);
                bool quiet = PlayerStatsHandler.ShouldReply("a", At(0), At(601), Hash("a"), out _);
                bool viaGate = HandlerCalls("OnRequest").Contains("ReplyIfChanged") && HandlerCalls("OnColonistRosterRequest").Contains("ReplyIfChanged");
                bool ok = first && soon && builtSoon == 1 && same && changed && clockBack && quiet && viaGate;
                return (ok, $"first={first} soon={soon} built={builtSoon} same={same} changed={changed} clockBack={clockBack} tenMinutesQuiet={quiet} gated={viaGate}");
            });

            Check("player stats: requests within ten seconds share one build; a new player, the window passing, the clock going back or a broadcast build again", () =>
            {
                const string kind = "kmh.selftest.shared";
                string user = "shared-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                int builds = 0;
                Func<object> Build = () => new { n = ++builds };
                long t0 = DateTime.UtcNow.Ticks;
                long At(int s) => t0 + TimeSpan.FromSeconds(s).Ticks;
                PlayerStatsHandler.ForgetSharedForTest(kind);
                try
                {
                    var a = PlayerStatsHandler.SharedBuild(kind, Build, At(0));
                    bool shared = ReferenceEquals(a, PlayerStatsHandler.SharedBuild(kind, Build, At(9))) && builds == 1;
                    PlayerStatsStore.EnsurePlayer(user);
                    PlayerStatsHandler.SharedBuild(kind, Build, At(9));
                    bool newPlayer = builds == 2;
                    PlayerStatsHandler.SharedBuild(kind, Build, At(20));
                    bool aged = builds == 3;
                    PlayerStatsHandler.SharedBuild(kind, Build, At(5));
                    bool clockBack = builds == 4;
                    var fresh = PlayerStatsHandler.SharedBuild(kind, Build, At(6), fresh: true);
                    bool keptFresh = builds == 5 && ReferenceEquals(fresh, PlayerStatsHandler.SharedBuild(kind, Build, At(7)));
                    // A request build still running when a broadcast builds must not replace the broadcast's.
                    PlayerStatsHandler.Built during = null;
                    PlayerStatsHandler.SharedBuild(kind, () => { during = PlayerStatsHandler.SharedBuild(kind, Build, At(31), fresh: true); return Build(); }, At(30));
                    bool laterWins = ReferenceEquals(during, PlayerStatsHandler.SharedBuild(kind, Build, At(32)));
                    // The real broadcast builds anew instead of re-sending a kept list.
                    string real = SubProtocol.KmhProtocol.Kind.PlayerStatsSnapshot;
                    object planted = new object();
                    PlayerStatsHandler.ForgetSharedForTest(real);
                    PlayerStatsHandler.SharedBuild(real, () => planted, DateTime.UtcNow.Ticks);
                    PlayerStatsHandler.BroadcastSnapshot();
                    bool broadcastFresh = !ReferenceEquals(planted, PlayerStatsHandler.SharedBuild(real, () => planted, DateTime.UtcNow.Ticks).Reply.Data);
                    // Two connections asking within the window get one build, sent to both as the same object.
                    var sent = new List<object>();
                    int asked = 0;
                    SubProtocol.KmhRouter.OutboundForTest = (c, k, d) => { if (k == kind + ".ask") sent.Add(d); };
                    try
                    {
                        foreach (string who in new[] { "ask1-", "ask2-" })
                        {
                            var c = new ServerClient(null, null, createListener: false);
                            c.GetData<UserFile>(new UserFile { Username = who + user });
                            PlayerStatsHandler.ReplyForTest(c, kind + ".ask", () => new { n = ++asked });
                        }
                    }
                    finally { SubProtocol.KmhRouter.OutboundForTest = null; }
                    bool oneForTwo = asked == 1 && sent.Count == 2 && ReferenceEquals(sent[0], sent[1]);
                    bool ok = shared && newPlayer && aged && clockBack && keptFresh && laterWins && broadcastFresh && oneForTwo;
                    return (ok, $"shared={shared} newPlayer={newPlayer} aged={aged} clockBack={clockBack} freshKept={keptFresh} laterStartedWins={laterWins} "
                              + $"broadcastBuildsAnew={broadcastFresh} twoAsksOneBuild={oneForTwo} ({asked} build(s), {sent.Count} sent) builds={builds}");
                }
                finally
                {
                    PlayerStatsHandler.ForgetSharedForTest(kind);
                    PlayerStatsHandler.ForgetSharedForTest(kind + ".ask");
                    PlayerStatsHandler.ForgetSharedForTest(SubProtocol.KmhProtocol.Kind.PlayerStatsSnapshot);
                    PlayerStatsStore.RemoveUser(user);
                }
            });

            Check("colonist records: the reply copies only what is sent and equals the full roster filtered and cut to 100", () =>
            {
                string tag = Guid.NewGuid().ToString("N").Substring(0, 6);
                var users = Enumerable.Range(0, 6).Select(i => $"rec{i}-{tag}").ToList();
                string hidden = users[0];
                try
                {
                    ColonyReport Report(int lost) => new ColonyReport
                    { SaveId = "save-r", ColonyName = "Ridge", ColonyAgeDays = 9, PawnsLost = lost, Roster = new List<ColonistEntry> { C("Gen" + lost, lost, 3) } };
                    foreach (string u in users) Global.KmhKnownIdentities.Learn(u, "selftest-global-" + u, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    foreach (string u in users) Global.KmhKnownIdentities.NotePlayed(u, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    for (int k = 0; k <= 25; k++) foreach (string u in users) PlayerStatsStore.ApplyColonyReport(u, Report(k));
                    var file = new Simulation.SimulatedAccountsFile { ExcludeFromRankings = true, Accounts = new List<string> { hidden } };
                    using (Simulation.SimulatedAccounts.UseForTest(file))
                    {
                        List<FallenColonistEntry> all = PlayerStatsStore.BuildColonistRoster().Fallen;
                        bool hiddenAmongNewest = all.Take(PlayerStatsHandler.MaxFallenSent).Any(f => f.Colonist.Owner == hidden);
                        string full = Persistence.JsonFileStore.ToJson(PlayerStatsHandler.ColonistRosterForClients(PlayerStatsStore.BuildColonistRoster()));
                        ColonistRosterSnapshot reply = PlayerStatsHandler.ColonistRosterReply();
                        string sent = Persistence.JsonFileStore.ToJson(reply);
                        bool same = full == sent;
                        bool cut = reply.Fallen.Count == PlayerStatsHandler.MaxFallenSent && reply.Fallen.All(f => f.Colonist.Owner != hidden)
                                && reply.Colonists.All(c => c.Owner != hidden);
                        bool viaReply = HandlerCalls("OnColonistRosterRequest").Contains("ColonistRosterReply");
                        bool ok = hiddenAmongNewest && same && cut && viaReply;
                        return (ok, $"hiddenAmongNewest={hiddenAmongNewest} same={same} cut={cut} wired={viaReply} fallen={all.Count}/{reply.Fallen.Count} ({sent.Length} vs {full.Length} chars)");
                    }
                }
                finally { foreach (string u in users) PlayerStatsStore.RemoveUser(u); }
            });

            Check("leaderboards: the kills board says hunted animals count, as the game's kill record does", () =>
            {
                string d = LeaderboardCatalog.Find("kills")?.Description ?? "";
                return (d.IndexOf("animals", StringComparison.OrdinalIgnoreCase) >= 0, d);
            });
        }

        private static string Sha256Hex(byte[] bytes)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return string.Concat(sha.ComputeHash(bytes).Select(x => x.ToString("x2")));
        }

        private static List<string> HandlerCalls(string method)
            => Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.PlayerStats.PlayerStatsHandler", method);

        internal const string CanonicalVector = "57d9cc4d33006343dd96d2e35e40581c721764af222784af31e6048dd0aaa82b";

        internal const string ImageVector = "cd3e36cc3494ddc70c56e5fec3c43d064eeab792e31ba7b6b3d04a52602ae2dc";

        internal const string ImagePngVector = "cfbe8b6899e4920915a0d974323b68547f7e749dbf81404882e09426a688c71c";
    }
}
