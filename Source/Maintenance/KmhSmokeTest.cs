using System;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Maintenance
{
    // Two separate questions: smoketest asks whether this server is healthy, selftest whether the code is correct.
    internal static class KmhSmokeTest
    {
        // Both halves are pure, because a working sweeper clears the event before the uptime would qualify.
        internal static readonly TimeSpan SweepCycle = TimeSpan.FromMinutes(1);

        // Under two cycles of uptime the sweep has not run yet, so a pending event is not evidence of a fault.
        internal static bool StuckEventsAnswerable(TimeSpan uptime) => uptime >= SweepCycle + SweepCycle;

        // Between ticks an expired event is legitimately still present, so only count past a whole extra cycle.
        internal static int CountOverdue(IEnumerable<long> endsUtcTicks, long nowTicks)
        {
            if (endsUtcTicks == null) return 0;
            long cutoff = nowTicks - (SweepCycle.Ticks * 2);
            int n = 0;
            foreach (long ends in endsUtcTicks) if (ends <= cutoff) n++;
            return n;
        }

        // Every client->server request kind that must have a live server handler, or that feature is silently dead.
        private static readonly (string Kind, string Feature)[] RequiredHandlers =
        {
            (KmhProtocol.Kind.PlayerStatsRequest,      "Standings"),
            (KmhProtocol.Kind.ColonyReport,            "Colony report intake"),
            (KmhProtocol.Kind.ColonistRequest,         "Colonist profile"),
            (KmhProtocol.Kind.ColonistRosterRequest,   "Colonist roster"),
            (KmhProtocol.Kind.SeasonArchiveRequest,    "Season archive"),
            (KmhProtocol.Kind.TreasuryRequest,         "Treasury"),
            (KmhProtocol.Kind.MarketplaceRequest,      "Marketplace"),
            (KmhProtocol.Kind.QuestRequest,            "Quest board"),
            (KmhProtocol.Kind.GuildRequest,            "Guilds"),
            (KmhProtocol.Kind.GuildLeaderboardRequest, "Guild leaderboard"),
            (KmhProtocol.Kind.LeaderboardsRequest,     "Leaderboards"),
            (KmhProtocol.Kind.AuctionRequest,          "Auctions"),
            (KmhProtocol.Kind.WantRequest,             "Want board"),
            (KmhProtocol.Kind.MailRequest,             "Player mail"),
            (KmhProtocol.Kind.ChatRequest,             "Colony Nexus chat"),
            (KmhProtocol.Kind.WorldRequest,            "World engine"),
            (KmhProtocol.Kind.WorldContribute,         "Global quest contribute"),
            (KmhProtocol.Kind.WorldDeliver,            "Global quest deliver"),
            (KmhProtocol.Kind.SiteRequest,             "Sites"),
            (KmhProtocol.Kind.RoadworksRequest,        "Roadworks"),
            (KmhProtocol.Kind.ReputationRequest,       "Reputation"),
            (KmhProtocol.Kind.LinkedAccountsRequest,   "Linked accounts"),
            (KmhProtocol.Kind.ItemLabels,              "Item catalog intake"),
            (KmhProtocol.Kind.EnforcementSnapshotRequest, "Config enforcement"),
        };

        // Pass/fail tally shared by both commands, so the two surfaces can't drift in how they report.
        private sealed class Checks
        {
            private readonly Action<string> _reply;
            private int _pass, _fail;

            public Checks(Action<string> reply) { _reply = reply; }

            public void One(string name, Func<(bool ok, string detail)> probe)
            {
                try
                {
                    (bool ok, string detail) = probe();
                    if (ok) { _pass++; _reply($"  PASS  {name}{Suffix(detail)}"); }
                    else    { _fail++; _reply($"  FAIL  {name}{Suffix(detail)}"); }
                }
                catch (Exception ex) { _fail++; _reply($"  FAIL  {name} - threw: {ex.Message}"); }
            }

            public void Suite(string suite, Func<System.Collections.Generic.IEnumerable<(string name, bool ok, string detail)>> run)
            {
                try { foreach ((string name, bool ok, string detail) in run()) One(name, () => (ok, detail)); }
                catch (Exception ex) { _fail++; _reply($"  FAIL  {suite} threw before reporting - {(ex.InnerException ?? ex).Message}"); }
            }

            public void Report(string noun)
                => _reply(_fail == 0
                    ? $"=== RESULT: PASS ({_pass}/{_pass + _fail} {noun}) ==="
                    : $"=== RESULT: FAIL ({_fail} of {_pass + _fail} {noun} failed - see above) ===");

            private static string Suffix(string detail) => string.IsNullOrEmpty(detail) ? "" : $" - {detail}";
        }

        // Must stay non-mutating: it runs against a live server.
        public static void Run(Action<string> reply)
        {
            Checks c = new Checks(reply);
            reply("=== Colony Nexus smoke test - live server health (non-mutating) ===");

            c.One("Protocol version", () =>
                (!string.IsNullOrEmpty(KmhProtocol.BuildVersion) && KmhProtocol.CurrentVersion > 0,
                 $"wire v{KmhProtocol.CurrentVersion}, build {KmhProtocol.BuildVersion}"));

            c.One("Storage read/write", () =>
                (Persistence.JsonFileStore.SelfTest(out string d), d));

            c.One("Data integrity", () =>
            {
                Persistence.KmhDataIntegrity.ScanResult r = Persistence.KmhDataIntegrity.Scan();
                return (!r.CriticalDamage, r.Summary);
            });

            foreach ((string kind, string feature) in RequiredHandlers)
                c.One($"Handler: {feature}", () =>
                    (KmhRouter.IsRegistered(kind), KmhRouter.IsRegistered(kind) ? kind : $"NO handler for {kind}"));

            c.One("Standings snapshot", () =>
            {
                var s = Features.PlayerStats.PlayerStatsStore.BuildSnapshot();
                return (s?.Entries != null, $"{s?.Entries?.Count ?? 0} player(s)");
            });
            c.One("Marketplace snapshot", () =>
            {
                var s = Features.Marketplace.MarketplaceStore.BuildSnapshot(null);
                return (s?.Listings != null, $"{s?.Listings?.Count ?? 0} listing(s)");
            });
            c.One("Quest snapshot", () =>
            {
                var s = Features.Quests.QuestStore.BuildSnapshot(null);
                return (s?.Quests != null, $"{s?.Quests?.Count ?? 0} quest(s)");
            });
            c.One("Auction snapshot", () =>
            {
                var s = Features.Auctions.AuctionStore.BuildSnapshot(null);
                return (s?.Auctions != null, $"{s?.Auctions?.Count ?? 0} auction(s)");
            });
            c.One("Want snapshot", () =>
            {
                var s = Features.WantBoard.WantStore.BuildSnapshot(null);
                return (s?.Wants != null, $"{s?.Wants?.Count ?? 0} want(s)");
            });
            c.One("Sites snapshot", () =>
            {
                var s = Features.Sites.SiteStore.BuildSnapshotFor("");
                return (s?.Sites != null, $"{s?.Sites?.Count ?? 0} site(s)");
            });
            c.One("Guilds", () => (true, $"{Features.Guilds.GuildStore.ListGuilds().Count} guild(s)"));
            c.One("World engine", () =>
                (true, $"{Features.World.WorldStore.ActiveEvents().Count} event(s), {Features.World.WorldStore.ActiveQuests().Count} global quest(s)"));

            // A zero-duration event that escapes the sweep stays live forever.
            c.One("No stuck world events", () =>
            {
                TimeSpan uptime = Main_.BootstrapUtc == DateTime.MinValue
                    ? TimeSpan.Zero : DateTime.UtcNow - Main_.BootstrapUtc;
                if (!StuckEventsAnswerable(uptime))
                    return (true, $"not asked - up {(int)uptime.TotalSeconds}s, under one sweep cycle");

                var ends = new List<long>();
                foreach (var e in Features.World.WorldStore.ActiveEvents()) if (e != null) ends.Add(e.EndsUtcTicks);
                int stuck = CountOverdue(ends, DateTime.UtcNow.Ticks);
                return (stuck == 0, stuck == 0 ? "none" : $"{stuck} event(s) overdue by more than a sweep cycle");
            });

            c.One("Economy invariant", () =>
            {
                long pool = Features.Marketplace.MarketplaceStore.HousePoolBalance();
                return (pool >= 0, $"house pool {Util.SilverFmt.Format(pool)}");
            });

            // Must answer whether Discord is on, off or failed; Discord being down must not break the server.
            c.One("Discord bridge safe", () =>
                (true, Features.Discord.DiscordBridge.DescribeStatus()));

            // An acceptance server keeps a real registration; in a self-test run none of it may reach that Global.
            c.One("Global isolation", () =>
            {
                if (!Features.Global.KmhGlobalSafety.SelfTestActive) return (true, "not a self-test run - Global is reached normally");
                if (Features.Global.KmhGlobalSafety.ProductionOptIn) return (true, $"self-test run with {Features.Global.KmhGlobalSafety.OptInEnvVar}=1 - a real Global is allowed");
                long escaped = Features.Global.KmhGlobalIsolationMonitor.Escaped;
                bool watching = Features.Global.KmhGlobalIsolationMonitor.Running;
                return (watching && escaped == 0,
                        $"self-test run: {Features.Global.KmhGlobalSafety.HeldBack} Global request(s) held back before sending, "
                        + $"{escaped} left the process{(escaped > 0 ? $" ({Features.Global.KmhGlobalIsolationMonitor.EscapedHosts})" : "")}"
                        + (watching ? "" : " - the request monitor is NOT running"));
            });

            // A failure here means a future RWT rename would strand owners on the "no server found" screen.
            c.One("RWT server discovery", () =>
            {
                bool ok = KmhRwtDiscoverySelfTest.Run(reply, out string detail);
                return (ok, detail);
            });

            c.Report("checks");
            reply("The build's contract/regression suite runs in the offline self-test runner (tools/server-selftest.ps1), never on a live server.");
        }

        // Suites seed and clear real stores, so on a live server this replaces players' state; offline runner only.
        public static void RunRegression(Action<string> reply)
        {
            if (!Features.Global.KmhGlobalSafety.SelfTestActive)
            {
                reply("kmh selftest only runs in the offline self-test runner (tools/server-selftest.ps1): it seeds and "
                    + "clears real stores, which on this server would overwrite players' guilds, federations and "
                    + "treasury operations. Use 'kmh smoketest' for a live health check.");
                return;
            }
            Checks c = new Checks(reply);
            reply("=== Colony Nexus self-test - build contract suite (synthetic data, non-mutating) ===");

            // The offline runner's own discovery (every *SelfTest, by name), each suite isolated: a throw stops only itself.
            foreach (Type t in System.Linq.Enumerable.OrderBy(typeof(KmhSmokeTest).Assembly.GetTypes(), x => x.Name, StringComparer.Ordinal))
            {
                if (!t.Name.EndsWith("SelfTest", StringComparison.Ordinal)) continue;
                System.Reflection.MethodInfo run = t.GetMethod("Run", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                                                                | System.Reflection.BindingFlags.Static, null, Type.EmptyTypes, null);
                if (run != null && typeof(System.Collections.Generic.IEnumerable<(string, bool, string)>).IsAssignableFrom(run.ReturnType))
                    c.Suite(t.Name, () => (System.Collections.Generic.IEnumerable<(string, bool, string)>)run.Invoke(null, null));
            }

            c.Report("contract checks");
            reply("This checks the BUILD, not this server. For live server health, run: kmh smoketest");
        }
    }
}
