using System;
using System.Collections.Generic;
using KMHServerAddon.Features.Sites.Dto;

namespace KMHServerAddon.Features.Sites
{
    // A slot is real production: a pre-migration username-only row must not hold a second one beside a named colonist.
    internal static class KmhSiteWorkerSelfTest
    {
        // Far outside any tile a fixture uses, so a leftover site cannot make a check pass by accident.
        private static int _nextTile = 880000;
        private static int Tile() => System.Threading.Interlocked.Increment(ref _nextTile);
        private static string User(string tag) => $"selftest_sw{tag}_" + Guid.NewGuid().ToString("N").Substring(0, 8);

        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe) => Diagnostics.KmhSelfTestResult.Check(r, name, probe);

            int Workers(int tile) => SiteStore.WorkerKeysForTest(tile).Count;

            Check("Sites: one colonist cannot be worked by two accounts at once", () =>
            {
                int tile = Tile();
                string a = User("a"), b = User("b");
                SiteStore.InsertSiteForTest(tile, a, 5);
                try
                {
                    var first = SiteStore.JoinWorker(a, tile, 5, "Rusty", 4242);
                    // The same pawn id from a different account is either a collision or a claim; both lose.
                    var second = SiteStore.JoinWorker(b, tile, 5, "Rusty", 4242);
                    var third = SiteStore.JoinWorker(b, tile, 5, "Mara", 4243);
                    bool ok = first.ok && !second.ok && third.ok && Workers(tile) == 2;
                    return (ok, ok ? "the second account is refused; a different colonist joins"
                                  : $"first={first.ok}, sameePawnOther={second.ok} ({second.reason}), "
                                    + $"otherPawn={third.ok}, workers={Workers(tile)} (expected 2)");
                }
                finally { SiteStore.RemoveSiteForTest(tile); }
            });

            Check("Sites: a site stops taking workers at its capacity", () =>
            {
                int tile = Tile();
                string owner = User("o");
                SiteStore.InsertSiteForTest(tile, owner, 2);
                try
                {
                    // Capacity is derived live from perks and housing, so the site's own number is only a floor.
                    int cap = SiteStore.MaxWorkersLive(SiteStore.SiteForTest(tile));
                    int joined = 0;
                    string lastReason = "";
                    for (int i = 0; i < cap + 3; i++)
                    {
                        var res = SiteStore.JoinWorker(User("w" + i), tile, 5, "Pawn" + i, 5000 + i);
                        if (res.ok) joined++; else lastReason = res.reason;
                    }
                    bool ok = joined == cap && Workers(tile) == cap && lastReason.Contains("full");
                    return (ok, ok ? $"{cap} joined, the next was refused: {lastReason}"
                                  : $"cap={cap}, joined={joined}, workers={Workers(tile)}, lastReason={lastReason}");
                }
                finally { SiteStore.RemoveSiteForTest(tile); }
            });

            Check("Sites: a colonist coming back from away does not push a full site over its capacity", () =>
            {
                int tile = Tile();
                string owner = User("o");
                SiteStore.InsertSiteForTest(tile, owner, 2);
                try
                {
                    int cap = SiteStore.MaxWorkersLive(SiteStore.SiteForTest(tile));
                    var names = new List<string>();
                    for (int i = 0; i < cap; i++) { names.Add(User("f" + i)); SiteStore.JoinWorker(names[i], tile, 5, "Pawn" + i, 9100 + i); }
                    // The first one leaves the tile, a newcomer takes the free slot, then the first one comes back.
                    SiteStore.JoinWorker(names[0], tile, 5, "Pawn0", 9100, present: false);
                    var newcomer = SiteStore.JoinWorker(User("n"), tile, 5, "Late", 9199);
                    var back = SiteStore.JoinWorker(names[0], tile, 5, "Pawn0", 9100);
                    int active = 0;
                    foreach (WorkerProgressDto wp in SiteStore.SiteForTest(tile).WorkerProgress.Values) if (wp != null && wp.IsActivePawnWorker) active++;
                    bool ok = newcomer.ok && !back.ok && active == cap;
                    return (ok, $"cap={cap} newcomer took the slot={newcomer.ok} return refused={!back.ok} ({back.reason}) active={active}");
                }
                finally { SiteStore.RemoveSiteForTest(tile); }
            });

            Check("Sites: a colonist refused at a full site on its return is told once, and its row says the site is full", () =>
            {
                int tile = Tile();
                string owner = User("o");
                SiteStore.InsertSiteForTest(tile, owner, 2);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                try
                {
                    int cap = SiteStore.MaxWorkersLive(SiteStore.SiteForTest(tile));
                    var names = new List<string>();
                    for (int i = 0; i < cap; i++) { names.Add(User("g" + i)); SiteStore.JoinWorker(names[i], tile, 5, "Pawn" + i, 9300 + i); }
                    SiteStore.JoinWorker(names[0], tile, 5, "Pawn0", 9300, present: false);
                    SiteStore.JoinWorker(User("n"), tile, 5, "Late", 9399);
                    var client = new ServerClient(null, null, createListener: false);
                    client.GetData<UserFile>(new UserFile { Username = names[0] });
                    int told = 0;
                    if (!SubProtocol.KmhRouter.IsRegistered(SubProtocol.KmhProtocol.Kind.SiteJoin)) SiteHandler.Register();
                    SubProtocol.KmhRouter.OutboundForTest = (c, k, d) => { if (c == client && k == SubProtocol.KmhProtocol.Kind.Notice) told++; };
                    void Report() => SubProtocol.KmhRouter.InvokeHandlerForTest(SubProtocol.KmhProtocol.Kind.SiteJoin, client, new SubProtocol.KmhEnvelope
                    {
                        Kind = SubProtocol.KmhProtocol.Kind.SiteJoin, Version = SubProtocol.KmhProtocol.CurrentVersion,
                        Data = new Newtonsoft.Json.Linq.JObject { ["tile"] = tile, ["pawn_load_id"] = 9300, ["pawn_name"] = "Pawn0", ["base_skill_level"] = 5, ["present"] = true },
                    });
                    Report();
                    int first = told;
                    Report();
                    int repeat = told - first;
                    string why = SiteStore.SiteForTest(tile).WorkerProgress[SiteWorkerKey.For(names[0], 9300)].BlockedReason;
                    bool ok = first == 1 && repeat == 0 && why == SiteStore.BlockedSiteFull;
                    return (ok, $"toldOnFirstRefusal={first} toldOnRepeat={repeat} row says '{why}'");
                }
                finally { SubProtocol.KmhRouter.OutboundForTest = hadOut; SiteStore.RemoveSiteForTest(tile); }
            });

            Check("Sites: a NaN in Sites.json or in a worker's XP reads as the floor, never as level 20 or a stalled site", () =>
            {
                var workers = new SiteWorkers { XpMultiplier = double.NaN }; workers.Clamp();
                var costs = new SiteCosts { PriceMultiplier = double.NaN, MinPerUnit = double.NaN }; costs.Clamp();
                var output = new SiteOutput { CycleMinutesPerRewardUnit = double.NaN };
                output.Tiers[0].CycleMultiplier = double.NaN; output.Tiers[0].CostMultiplier = double.NaN;
                output.Clamp();
                int level = new WorkerProgressDto { Xp = double.NaN }.EarnedLevel;
                bool ok = workers.XpMultiplier == 0 && costs.PriceMultiplier == 0.1 && costs.MinPerUnit == 0
                       && output.CycleMinutesPerRewardUnit == 0 && output.Tiers[0].CycleMultiplier == 0.01
                       && output.Tiers[0].CostMultiplier == 0.01 && level == 0;
                return (ok, $"xp x{workers.XpMultiplier} price x{costs.PriceMultiplier} min {costs.MinPerUnit} cycle {output.CycleMinutesPerRewardUnit} "
                          + $"tier cycle x{output.Tiers[0].CycleMultiplier} tier cost x{output.Tiers[0].CostMultiplier} NaN-XP level {level}");
            });

            Check("Sites: one player cannot fill a site with their own colonists", () =>
            {
                int perPlayer = SitesConfig.Current.Limits.WorkersPerPlayerPerSite;
                if (perPlayer <= 0)
                    return (true, "no per-player limit is configured on this server");

                int tile = Tile();
                string owner = User("o"), who = User("p");
                SiteStore.InsertSiteForTest(tile, owner, 20);
                try
                {
                    int joined = 0;
                    string lastReason = "";
                    for (int i = 0; i < perPlayer + 2; i++)
                    {
                        var res = SiteStore.JoinWorker(who, tile, 5, "Pawn" + i, 6000 + i);
                        if (res.ok) joined++; else lastReason = res.reason;
                    }
                    bool ok = joined == perPlayer && Workers(tile) == perPlayer;
                    return (ok, ok ? $"{perPlayer} of that player's colonists accepted, the rest refused: {lastReason}"
                                  : $"limit={perPlayer}, joined={joined}, workers={Workers(tile)}, last={lastReason}");
                }
                finally { SiteStore.RemoveSiteForTest(tile); }
            });

            Check("Sites: a migrated username-only worker does not keep a slot beside its own colonist", () =>
            {
                // Old rows were keyed per account; one surviving a named colonist takes two slots and is paid twice.
                int tile = Tile();
                string owner = User("o"), who = User("m");
                SiteStore.InsertSiteForTest(tile, owner, 5);
                try
                {
                    SiteStore.InsertLegacyWorkerForTest(tile, who);
                    int before = Workers(tile);
                    WorkerProgressDto legacyRow = SiteStore.SiteForTest(tile).WorkerProgress[who];
                    legacyRow.Xp = 4321; legacyRow.CyclesCompleted = 17; legacyRow.Destination = SiteEntry.DestStorage;

                    var res = SiteStore.JoinWorker(who, tile, 5, "Rusty", 7777);
                    var second = SiteStore.JoinWorker(who, tile, 5, "Mara", 7778);
                    List<string> keys = SiteStore.WorkerKeysForTest(tile);
                    bool legacyGone = !keys.Contains(who);
                    bool perPawnThere = keys.Contains(SiteWorkerKey.For(who, 7777));
                    // The first named colonist inherits the row once; a second colonist starts fresh.
                    WorkerProgressDto heir = SiteStore.SiteForTest(tile).WorkerProgress[SiteWorkerKey.For(who, 7777)];
                    WorkerProgressDto other = second.ok ? SiteStore.SiteForTest(tile).WorkerProgress[SiteWorkerKey.For(who, 7778)] : null;
                    bool carried = heir.Xp == 4321 && heir.CyclesCompleted == 17 && heir.Destination == SiteEntry.DestStorage
                                && (other == null || (other.Xp == 0 && other.CyclesCompleted == 0));

                    bool ok = before == 1 && res.ok && legacyGone && perPawnThere && carried
                           && keys.Count == (second.ok ? 2 : 1);
                    return (ok, ok ? "the legacy row was replaced, not added to, and its progress went to the first colonist only"
                                  : $"before={before}, joined={res.ok} ({res.reason}), after={keys.Count} "
                                    + $"[{string.Join(", ", keys)}], legacyRemoved={legacyGone}, perPawn={perPawnThere} "
                                    + "- ONE PLAYER HOLDS TWO SLOTS ON ONE SITE");
                }
                finally { SiteStore.RemoveSiteForTest(tile); }
            });

            Check("Sites: rejoining the same colonist refreshes it rather than taking another slot", () =>
            {
                int tile = Tile();
                string owner = User("o"), who = User("j");
                SiteStore.InsertSiteForTest(tile, owner, 5);
                try
                {
                    var first = SiteStore.JoinWorker(who, tile, 5, "Rusty", 8100);
                    var again = SiteStore.JoinWorker(who, tile, 9, "Rusty Renamed", 8100);
                    List<string> keys = SiteStore.WorkerKeysForTest(tile);
                    bool ok = first.ok && again.ok && keys.Count == 1;
                    return (ok, ok ? "a reconnect updates the existing row"
                                  : $"first={first.ok}, again={again.ok} ({again.reason}), workers={keys.Count}");
                }
                finally { SiteStore.RemoveSiteForTest(tile); }
            });

            Check("Sites: leaving takes only the colonist named, and leaving twice is refused", () =>
            {
                int tile = Tile();
                string owner = User("o"), who = User("l");
                SiteStore.InsertSiteForTest(tile, owner, 5);
                try
                {
                    SiteStore.JoinWorker(who, tile, 5, "Rusty", 8200);
                    SiteStore.JoinWorker(who, tile, 5, "Mara", 8201);
                    int both = Workers(tile);

                    var left = SiteStore.LeaveWorker(who, tile, 8200);
                    int afterOne = Workers(tile);
                    var twice = SiteStore.LeaveWorker(who, tile, 8200);
                    // No pawn named: every colonist that account has on the site comes off at once.
                    var all = SiteStore.LeaveWorker(who, tile);
                    int afterAll = Workers(tile);

                    bool ok = both == 2 && left.ok && afterOne == 1 && !twice.ok && all.ok && afterAll == 0;
                    return (ok, ok ? "one colonist left, the repeat refused, then the account's rest came off"
                                  : $"both={both}, leftOne={left.ok}, afterOne={afterOne}, repeat={twice.ok}, "
                                    + $"leftAll={all.ok}, afterAll={afterAll}");
                }
                finally { SiteStore.RemoveSiteForTest(tile); }
            });

            Check("Sites: a worker on a site that no longer exists is refused, not created", () =>
            {
                int tile = Tile();
                string who = User("g");
                var res = SiteStore.JoinWorker(who, tile, 5, "Ghost", 8300);
                var leave = SiteStore.LeaveWorker(who, tile, 8300);
                bool ok = !res.ok && !leave.ok;
                return (ok, ok ? "no site, no worker" : $"joined={res.ok} ({res.reason}), left={leave.ok}");
            });

            Check("Sites: RimWorld Together resetting a save takes that player's colonists off every site and keeps the sites", () =>
            {
                int tile = Tile(), other = Tile();
                string a = User("r"), b = User("s");
                SiteStore.InsertSiteForTest(tile, a, 5);
                SiteStore.InsertSiteForTest(other, b, 5);
                var h = new HarmonyLib.Harmony("kmh.selftest.save-reset");
                try
                {
                    // Bound as at boot, so a renamed RWT method or parameter fails here rather than in a live reset.
                    h.CreateClassProcessor(typeof(Patch_PM_Saves_ResetPlayerData)).Patch();
                    var info = HarmonyLib.Harmony.GetPatchInfo(HarmonyLib.AccessTools.DeclaredMethod(typeof(PM_Saves), nameof(PM_Saves.ResetPlayerData)));
                    bool bound = info != null && System.Linq.Enumerable.Any(info.Postfixes, p => p.owner == h.Id);
                    bool joined = SiteStore.JoinWorker(a, tile, 5, "Rusty", 8400).ok && SiteStore.JoinWorker(b, tile, 5, "Mara", 8401).ok
                               && SiteStore.JoinWorker(a, other, 5, "Ann", 8402).ok;
                    Patch_PM_Saves_ResetPlayerData.Postfix(a);
                    List<string> here = SiteStore.WorkerKeysForTest(tile), there = SiteStore.WorkerKeysForTest(other);
                    string owner = SiteStore.SiteForTest(tile)?.OwnerUsername;
                    bool ok = bound && joined && here.Count == 1 && SiteWorkerKey.IsOwnedBy(here[0], b) && there.Count == 0 && owner == a;
                    return (ok, ok ? "their rows went; the other player's row and both sites stayed"
                                  : $"bound={bound}, joined={joined}, here=[{string.Join(",", here)}], there=[{string.Join(",", there)}], owner={owner}");
                }
                finally
                {
                    h.UnpatchAll(h.Id);
                    SiteStore.RemoveSiteForTest(tile);
                    SiteStore.RemoveSiteForTest(other);
                }
            });

            Check("Sites: a worker survives a save and reload with its colonist still named", () =>
            {
                int tile = Tile();
                string owner = User("o"), who = User("s");
                SiteStore.InsertSiteForTest(tile, owner, 5);
                try
                {
                    if (!SiteStore.JoinWorker(who, tile, 7, "Rusty", 8400).ok) return (false, "join");
                    if (!SiteStore.SaveToDisk()) return (false, "save");
                    SiteStore.LoadFromDisk();

                    List<string> keys = SiteStore.WorkerKeysForTest(tile);
                    SiteEntry s = SiteStore.SiteForTest(tile);
                    bool named = s != null && s.WorkerProgress.TryGetValue(SiteWorkerKey.For(who, 8400),
                                                                          out WorkerProgressDto wp)
                              && wp != null && wp.PawnLoadId == 8400 && wp.PawnName == "Rusty" && !wp.Legacy;
                    bool ok = keys.Count == 1 && named;
                    return (ok, ok ? "the pawn id and name came back from disk"
                                  : $"workers={keys.Count}, named={named}");
                }
                finally { SiteStore.RemoveSiteForTest(tile); SiteStore.SaveToDisk(); }
            });

            // A broadcast shares one board among players who see the same sites; nobody may get another player's view.
            Check("Sites: a broadcast's shared boards equal each player's own board, and equal views share one", () =>
            {
                int pub = Tile(), priv = Tile(), claim = Tile();
                string owner = User("own"), claimer = User("cl"), z = User("z"), w = User("w");
                SiteStore.InsertSiteForTest(pub, owner, 5);
                SiteStore.InsertSiteForTest(priv, owner, 5);
                SiteStore.InsertSiteForTest(claim, "", 5);
                try
                {
                    SiteStore.SiteForTest(priv).AccessMode = SiteEntry.AccessPrivate;
                    SiteEntry outpost = SiteStore.SiteForTest(claim);
                    outpost.OwnerKind = SiteEntry.OwnerSystem;
                    outpost.OutpostState = SiteEntry.OutpostClaimable;
                    outpost.ClaimEligibleUsername = claimer;
                    var mine = new HashSet<int> { pub, priv, claim };
                    string Ours(Dto.SiteSnapshot s)
                    {
                        List<SiteEntry> l = s.Sites.FindAll(e => mine.Contains(e.Tile));
                        l.Sort((a, b) => a.Tile.CompareTo(b.Tile));
                        return Newtonsoft.Json.JsonConvert.SerializeObject(l);
                    }

                    Func<string, Dto.SiteSnapshot> board = SiteStore.BoardsForBroadcast();
                    var shared = new Dictionary<string, Dto.SiteSnapshot>();
                    foreach (string u in new[] { owner, claimer, z, w }) shared[u] = board(u);
                    var wrong = new List<string>();
                    foreach (string u in new[] { owner, claimer, z, w })
                        if (Ours(shared[u]) != Ours(SiteStore.BuildSnapshotFor(u))) wrong.Add(u == owner ? "owner" : u == claimer ? "claimer" : "player");
                    bool privateHidden = !shared[z].Sites.Exists(e => e.Tile == priv) && shared[owner].Sites.Exists(e => e.Tile == priv);
                    bool claimOnlyForClaimer = shared[claimer].Sites.Find(e => e.Tile == claim)?.CanClaim == true
                                            && shared[z].Sites.Find(e => e.Tile == claim)?.CanClaim == false;
                    bool sharedOne = ReferenceEquals(shared[z], shared[w]) && !ReferenceEquals(shared[z], shared[claimer]);
                    bool ok = wrong.Count == 0 && privateHidden && claimOnlyForClaimer && sharedOne;
                    return (ok, $"differs for: {string.Join(",", wrong)}; private hidden={privateHidden}, claim only for claimer={claimOnlyForClaimer}, equal views shared={sharedOne}");
                }
                finally { SiteStore.RemoveSiteForTest(pub); SiteStore.RemoveSiteForTest(priv); SiteStore.RemoveSiteForTest(claim); }
            });

            return r;
        }
    }
}
