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

            Check("Sites: two players' colonists that share a pawn id each hold their own slot, and neither is counted twice", () =>
            {
                int tile = Tile();
                string a = User("a"), b = User("b");
                SiteStore.InsertSiteForTest(tile, a, 5);
                try
                {
                    // Each player's game numbers its own pawns, and a shared world seed makes equal ids likely.
                    var first = SiteStore.JoinWorker(a, tile, 5, "Rusty", 4242);
                    var second = SiteStore.JoinWorker(b, tile, 5, "Rusty", 4242);
                    var again = SiteStore.JoinWorker(a, tile, 5, "Rusty", 4242);
                    bool ok = first.ok && second.ok && again.ok && Workers(tile) == 2
                           && SiteStore.HasWorkerRow(a, tile, 4242) && SiteStore.HasWorkerRow(b, tile, 4242);
                    return (ok, ok ? "both accounts' colonist 4242 work; the first account's re-join keeps one row"
                                  : $"first={first.ok}, other account={second.ok} ({second.reason}), "
                                    + $"re-join={again.ok}, workers={Workers(tile)} (expected 2)");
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

            Check("Sites: losing housing pauses the newest colonists over the new capacity, and a freed slot takes one back", () =>
            {
                int tile = Tile();
                string owner = User("o");
                SiteStore.InsertSiteForTest(tile, owner, 5);
                try
                {
                    SiteEntry s = SiteStore.SiteForTest(tile);
                    s.Buildings = new List<SiteBuilding> { new SiteBuilding { Kind = SiteBuilding.KindHousing, State = SiteBuilding.StateOperational } };
                    int high = SiteStore.MaxWorkersLive(s);
                    var names = new List<string>();
                    for (int i = 0; i < high; i++) { names.Add(User("h" + i)); SiteStore.JoinWorker(names[i], tile, 5, "H" + i, 9500 + i); }
                    s.Buildings.Clear();
                    int low = SiteStore.MaxWorkersLive(s);
                    SiteStore.BlockRevokedLocked(s);
                    int Active() { int n = 0; foreach (WorkerProgressDto wp in s.WorkerProgress.Values) if (wp != null && wp.IsActivePawnWorker) n++; return n; }
                    int afterTrim = Active();
                    string newest = s.WorkerProgress[SiteWorkerKey.For(names[high - 1], 9500 + high - 1)].BlockedReason;
                    string oldest = s.WorkerProgress[SiteWorkerKey.For(names[0], 9500)].BlockedReason ?? "";
                    SiteStore.LeaveWorker(names[0], tile, 9500);
                    var back = SiteStore.JoinWorker(names[high - 1], tile, 5, "H" + (high - 1), 9500 + high - 1);
                    bool ok = high > low && afterTrim == low && newest == SiteStore.BlockedSiteFull && oldest.Length == 0 && back.ok && Active() == low;
                    return (ok, $"cap {high}->{low}, active after trim={afterTrim}, newest '{newest}', oldest '{oldest}', back={back.ok} ({back.reason}), active={Active()}");
                }
                finally { SiteStore.RemoveSiteForTest(tile); }
            });

            Check("Sites: a colonist that leaves while its player is shut out is not paid for when access comes back", () =>
            {
                int tile = Tile();
                string owner = User("o"), w = User("r");
                SiteStore.InsertSiteForTest(tile, owner, 5);
                try
                {
                    SiteStore.JoinWorker(w, tile, 5, "R", 9600);
                    SiteEntry s = SiteStore.SiteForTest(tile);
                    WorkerProgressDto row = s.WorkerProgress[SiteWorkerKey.For(w, 9600)];
                    s.AccessMode = SiteEntry.AccessPrivate;
                    SiteStore.BlockRevokedLocked(s);
                    bool revoked = row.BlockedReason == SiteStore.BlockedAccessRevoked;
                    var away = SiteStore.JoinWorker(w, tile, 5, "R", 9600, present: false);
                    s.AccessMode = SiteEntry.AccessPublic;
                    SiteStore.BlockRevokedLocked(s);
                    bool stillPaused = !row.IsActivePawnWorker && row.BlockedReason == SiteStore.BlockedPawnAway;
                    var back = SiteStore.JoinWorker(w, tile, 5, "R", 9600);
                    bool ok = revoked && !away.ok && stillPaused && back.ok && row.IsActivePawnWorker;
                    return (ok, $"revoked={revoked} awayRefused={!away.ok} pausedAfterAccess={stillPaused} ('{row.BlockedReason}') back={back.ok}");
                }
                finally { SiteStore.RemoveSiteForTest(tile); }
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

            Check("Sites: clients are told the per-player limit the join enforces", () =>
            {
                int sent = SiteStore.BuildSnapshotFor(User("v")).WorkersPerPlayerPerSite;
                int config = SitesConfig.Current.Limits.WorkersPerPlayerPerSite;
                return (sent == config, $"snapshot says {sent}, Sites.json says {config}");
            });

            Check("Sites: two players each add several colonists until the site's housing is full", () =>
            {
                int perPlayer = SitesConfig.Current.Limits.WorkersPerPlayerPerSite;
                int tile = Tile();
                string owner = User("o"), a = User("a"), b = User("b");
                SiteStore.InsertSiteForTest(tile, owner, 5);
                try
                {
                    int cap = SiteStore.MaxWorkersLive(SiteStore.SiteForTest(tile));
                    int each = perPlayer > 0 ? Math.Min(3, perPlayer) : 3;
                    int okA = 0, okB = 0;
                    string last = "";
                    for (int i = 0; i < 3; i++) { var res = SiteStore.JoinWorker(a, tile, 5, "A" + i, 8100 + i); if (res.ok) okA++; else last = res.reason; }
                    for (int i = 0; i < 3; i++) { var res = SiteStore.JoinWorker(b, tile, 5, "B" + i, 8200 + i); if (res.ok) okB++; else last = res.reason; }
                    int wantA = Math.Min(each, cap), wantB = Math.Min(each, cap - wantA);
                    bool ok = okA == wantA && okB == wantB && Workers(tile) == wantA + wantB;
                    return (ok, $"capacity {cap}, limit {perPlayer}: first player {okA}/{wantA}, second {okB}/{wantB}, last refusal: {last}");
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

            
            Check("Quest sites: only the owner's own list adds or ends its records; another player's list can neither take nor end them", () =>
            {
                string a = User("qa"), b = User("qb");
                int t1 = Tile(), t2 = Tile(), t3 = Tile();
                var now = DateTime.UtcNow;
                try
                {
                    var first = World.QuestSiteStore.Replace(a, new[] { t1, t2 }, null, null, now);
                    var other = World.QuestSiteStore.Replace(b, new[] { t1, t3 }, null, null, now);
                    bool held = World.QuestSiteStore.ReservedBy(t1) == a && World.QuestSiteStore.ReservedBy(t3) == b && other.Refused.Count == 1;
                    World.QuestSiteStore.Replace(b, new int[0], null, null, now);
                    bool untouched = World.QuestSiteStore.ReservedBy(t1) == a && World.QuestSiteStore.ReservedBy(t2) == a && World.QuestSiteStore.ReservedBy(t3) == null;
                    var ended = World.QuestSiteStore.Replace(a, new[] { t2 }, null, null, now);
                    bool endedByOwner = ended.Changed && World.QuestSiteStore.ReservedBy(t1) == null && World.QuestSiteStore.ReservedBy(t2) == a;
                    bool ok = first.Changed && first.Kept == 2 && held && untouched && endedByOwner;
                    return (ok, $"owner kept {first.Kept}; other's claim on it refused={held}; other's empty list left the owner's={untouched}; owner ended one={endedByOwner}");
                }
                finally { World.QuestSiteStore.ClearForTest(a); World.QuestSiteStore.ClearForTest(b); }
            });

            Check("Quest sites: a tile a settlement, site or outpost holds is not taken, layers stay apart, and bad or excess entries are refused", () =>
            {
                string a = User("qc"), b = User("qd");
                int busy = Tile(), free = Tile();
                var now = DateTime.UtcNow;
                try
                {
                    var r = World.QuestSiteStore.Replace(a, new[] { busy, free, busy, -1, 70_000_000 }, new[] { 0, 0, 1, 0, 0 }, t => t == busy, now);
                    bool surfaceRefused = World.QuestSiteStore.ReservedBy(busy) == null && World.QuestSiteStore.ReservedBy(free) == a;
                    bool orbitKept = World.QuestSiteStore.ReservedBy(busy, 1) == a;
                    bool badRefused = r.Refused.Exists(x => x.Contains("-1")) && r.Refused.Exists(x => x.Contains("70000000"));
                    var many = new List<int>();
                    for (int i = 0; i < World.QuestSiteStore.MaxPerOwner + 5; i++) many.Add(Tile());
                    var capped = World.QuestSiteStore.Replace(b, many, null, null, now);
                    bool cap = capped.Kept == World.QuestSiteStore.MaxPerOwner && capped.Refused.Count == 5;
                    bool ok = surfaceRefused && orbitKept && badRefused && cap && r.Kept == 2;
                    return (ok, $"surface tile under a settlement refused, free kept={surfaceRefused}; same tile id in orbit kept={orbitKept}; bad ids refused={badRefused}; cap {capped.Kept}/{many.Count}={cap}");
                }
                finally { World.QuestSiteStore.ClearForTest(a); World.QuestSiteStore.ClearForTest(b); }
            });

            Check("Quest sites: a quest site's tile refuses a production site, an outpost and a guild hall, and the frontier never proposes it", () =>
            {
                string a = User("qe"), builder = User("qf");
                int tile = Tile();
                SitesConfig cfg = SitesConfig.Current;
                bool wasArch = cfg.Archetypes.Enabled, wasCustom = cfg.AllowCustomSites;
                int wasCap = cfg.Limits.PerPlayer, wasCooldown = cfg.Limits.BuildCooldownMinutes;
                // Priced as the owner would, so the build reaches the tile check instead of stopping at an unpriced item.
                (long priorValue, bool priorPinned) = ItemLabels.ItemLabelCache.ValueInfo("Steel");
                try
                {
                    ItemLabels.ItemLabelCache.OwnerSetValue("Steel", 2);
                    cfg.Archetypes.Enabled = false; cfg.AllowCustomSites = true; cfg.Limits.PerPlayer = 0; cfg.Limits.BuildCooldownMinutes = 0;
                    World.QuestSiteStore.Replace(a, new[] { tile }, null, null, DateTime.UtcNow);
                    var built = SiteStore.Build(builder, tile, "Steel", 1, 1f, Dto.SiteEntry.AccessPublic, 10, Dto.SiteEntry.DestTreasury, 1, SiteArchetypes.Custom);
                    var outpost = SiteStore.EstablishOutpost(tile, Dto.SiteEntry.TemplateRuins, "", 0);
                    var hall = Guilds.GuildStore.SetGuildHall(builder, tile);
                    bool frontier = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Frontier.KmhWorldDirector", "Tick").Contains("SurfaceTiles");
                    bool ok = !built.ok && built.reason.Contains("quest site") && !outpost.ok && outpost.reason.Contains("quest site")
                              && !hall.ok && hall.reason.Contains("quest site") && SiteStore.SiteForTest(tile) == null && frontier;
                    return (ok, $"build={built.ok} ({built.reason}); outpost={outpost.ok} ({outpost.reason}); guild hall={hall.ok} ({hall.reason}); frontier skips quest tiles={frontier}");
                }
                finally
                {
                    ItemLabels.ItemLabelCache.OwnerSetValue("Steel", priorPinned ? priorValue : 0);
                    cfg.Archetypes.Enabled = wasArch; cfg.AllowCustomSites = wasCustom; cfg.Limits.PerPlayer = wasCap; cfg.Limits.BuildCooldownMinutes = wasCooldown;
                    SiteStore.RemoveSiteForTest(tile);
                    World.QuestSiteStore.ClearForTest(a);
                }
            });

            Check("Quest sites: the shown list says only whose site holds which tile, one list serves everyone, and only a client that shows quest sites gets it", () =>
            {
                string a = User("qg");
                int tile = Tile();
                try
                {
                    World.QuestSiteStore.Replace(a, new[] { tile }, new[] { 1 }, null, DateTime.UtcNow);
                    World.Dto.QuestSiteSnapshot one = World.QuestSiteStore.Snapshot(), two = World.QuestSiteStore.Snapshot();
                    var entry = Newtonsoft.Json.Linq.JObject.FromObject(one.Sites.Find(e => e.Owner == a));
                    var fields = new List<string>();
                    foreach (var prop in entry.Properties()) fields.Add(prop.Name);
                    fields.Sort(StringComparer.Ordinal);
                    bool only = string.Join(",", fields) == "layer,owner,tile" && (int)entry["layer"] == 1 && (int)entry["tile"] == tile;
                    bool gated = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.World.QuestSiteHandler", "SendSnapshotTo").Contains("Wants")
                                 && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.World.QuestSiteHandler", "Wants").Contains("ClientDeclares")
                                 && !World.QuestSiteHandler.Wants(null);
                    bool ok = only && ReferenceEquals(one, two) && gated;
                    return (ok, $"fields [{string.Join(",", fields)}]; shared={ReferenceEquals(one, two)}; sent only to declaring clients={gated}");
                }
                finally { World.QuestSiteStore.ClearForTest(a); }
            });

            Check("Quest sites: a RimWorld Together map object put on another player's quest site is not stored or handed out, on that layer only", () =>
            {
                string a = User("qk"), b = User("ql");
                int tile = Tile();
                try
                {
                    World.QuestSiteStore.Replace(a, new[] { tile }, null, null, DateTime.UtcNow);
                    bool onIt = !World.Patch_PM_WorldObject_QuestTiles.Allows(null, new { Tile = tile, Layer = 0 });
                    bool otherLayer = World.Patch_PM_WorldObject_QuestTiles.Allows(null, new { Tile = tile, Layer = 1 });
                    bool freeTile = World.Patch_PM_WorldObject_QuestTiles.Allows(null, new { Tile = tile + 1, Layer = 0 });
                    bool hooked = World.Patch_PM_WorldObject_QuestTiles.Target() != null;
                    bool ok = onIt && otherLayer && freeTile && hooked;
                    return (ok, $"refused on the quest tile={onIt}; same id on another layer kept={otherLayer}; free tile kept={freeTile}; RWT add found={hooked}");
                }
                finally { World.QuestSiteStore.ClearForTest(a); World.QuestSiteStore.ClearForTest(b); }
            });

            Check("Quest sites: a record its owner has not refreshed for a month is dropped, a reset save drops its owner's, and the list survives a restart", () =>
            {
                string old = User("qh"), live = User("qi"), reset = User("qj");
                int t1 = Tile(), t2 = Tile(), t3 = Tile();
                var now = DateTime.UtcNow;
                try
                {
                    World.QuestSiteStore.Replace(old, new[] { t1 }, null, null, now);
                    World.QuestSiteStore.AgeForTest(old, World.QuestSiteStore.Unrefreshed + TimeSpan.FromDays(1));
                    World.QuestSiteStore.Replace(live, new[] { t2 }, null, null, now);
                    bool stale = World.QuestSiteStore.ReservedBy(t1) == null && World.QuestSiteStore.ReservedBy(t2) == live;
                    World.QuestSiteStore.Replace(reset, new[] { t3 }, null, null, now);
                    Patch_PM_Saves_ResetPlayerData.Postfix(reset);
                    bool dropped = World.QuestSiteStore.ReservedBy(t3) == null;
                    bool saved = World.QuestSiteStore.SaveToDisk();
                    World.QuestSiteStore.ClearForTest(live);
                    World.QuestSiteStore.LoadFromDisk();
                    bool reloaded = saved && World.QuestSiteStore.ReservedBy(t2) == live;
                    bool ok = stale && dropped && reloaded;
                    return (ok, $"month-old dropped={stale}; reset save dropped={dropped}; restored after a restart={reloaded}");
                }
                finally
                {
                    World.QuestSiteStore.ClearForTest(old); World.QuestSiteStore.ClearForTest(live); World.QuestSiteStore.ClearForTest(reset);
                    World.QuestSiteStore.SaveToDisk();
                }
            });

            Check("Quest sites: a month-old record dropped by another player's sync is saved and sent out, and one account's syncs faster than a client sends are dropped", () =>
            {
                string old = User("qr"), live = User("qs");
                int t1 = Tile(), t2 = Tile();
                var now = DateTime.UtcNow;
                try
                {
                    World.QuestSiteStore.Replace(old, new[] { t1 }, null, null, now);
                    World.QuestSiteStore.Replace(live, new[] { t2 }, null, null, now);
                    World.QuestSiteStore.AgeForTest(old, World.QuestSiteStore.Unrefreshed + TimeSpan.FromDays(1));
                    var same = World.QuestSiteStore.Replace(live, new[] { t2 }, null, null, now);
                    bool pruneShared = same.Changed && World.QuestSiteStore.ReservedBy(t1) == null;
                    long t0 = now.Ticks, gap = TimeSpan.FromMilliseconds(World.QuestSiteHandler.MinSyncGapMs).Ticks;
                    bool paced = !World.QuestSiteHandler.TooSoon(live, t0) && World.QuestSiteHandler.TooSoon(live, t0 + gap / 2)
                                 && !World.QuestSiteHandler.TooSoon(old, t0 + gap / 2) && !World.QuestSiteHandler.TooSoon(live, t0 + gap + 1);
                    bool wired = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.World.QuestSiteHandler", "OnSync").Contains("TooSoon");
                    return (pruneShared && paced && wired, $"prune counts as a change={pruneShared}; second sync inside {World.QuestSiteHandler.MinSyncGapMs} ms dropped, other account and a later one kept={paced}; the sync handler checks={wired}");
                }
                finally { World.QuestSiteStore.ClearForTest(old); World.QuestSiteStore.ClearForTest(live); }
            });

            Check("Quest sites: once an unreadable file lost the adoption ledger, RimWorld Together records are never adopted again, across a restart", () =>
            {
                string a = User("qt");
                int t1 = Tile();
                var now = DateTime.UtcNow;
                bool was = World.QuestSiteStore.AdoptionStopped;
                try
                {
                    World.QuestSiteStore.StopAdoptionForTest(true);
                    var r = World.QuestSiteStore.AdoptRwtRecords(new List<(string, int, int)> { (a, 0, t1) }, null, now);
                    bool refused = r.Stopped && r.Adopted == 0 && World.QuestSiteStore.ReservedBy(t1) == null;
                    bool saved = World.QuestSiteStore.SaveToDisk();
                    World.QuestSiteStore.StopAdoptionForTest(false);
                    World.QuestSiteStore.LoadFromDisk();
                    bool kept = saved && World.QuestSiteStore.AdoptionStopped;
                    return (refused && kept, $"adoption refused={refused}; still refused after a restart={kept}");
                }
                finally { World.QuestSiteStore.StopAdoptionForTest(was); World.QuestSiteStore.ClearForTest(a); World.QuestSiteStore.SaveToDisk(); }
            });

            Check("Quest sites: RimWorld Together's resetserver drops every quest site once the world is gone, and leaves them when a world still stands", () =>
            {
                string a = User("qu");
                int t1 = Tile();
                List<World.Dto.QuestSiteRecord> live = World.QuestSiteStore.ExportForTest();
                try
                {
                    World.QuestSiteStore.Replace(a, new[] { t1 }, null, null, DateTime.UtcNow);
                    World.Patch_CMD_ResetServer_QuestSites.WorldForTest = () => true;
                    World.Patch_CMD_ResetServer_QuestSites.Postfix(true);
                    bool keptWithWorld = World.QuestSiteStore.ReservedBy(t1) == a;
                    World.Patch_CMD_ResetServer_QuestSites.WorldForTest = () => false;
                    World.Patch_CMD_ResetServer_QuestSites.Postfix(false);
                    bool keptWithoutOne = World.QuestSiteStore.ReservedBy(t1) == a;
                    World.Patch_CMD_ResetServer_QuestSites.Postfix(true);
                    bool dropped = World.QuestSiteStore.Count == 0;
#if RWT_RT
                    bool hooked = World.Patch_CMD_ResetServer_QuestSites.Target() != null;
#else
                    bool hooked = true;
#endif
                    return (keptWithWorld && keptWithoutOne && dropped && hooked,
                            $"world still there kept={keptWithWorld}; no world before kept={keptWithoutOne}; world gone dropped all={dropped}; resetserver hooked={hooked}");
                }
                finally
                {
                    World.Patch_CMD_ResetServer_QuestSites.WorldForTest = null;
                    World.QuestSiteStore.ImportForTest(live);
                    World.QuestSiteStore.SaveToDisk();
                    World.QuestSiteHandler.BroadcastSnapshot();
                }
            });

#if RWT_RT
            Check("Quest sites: RimWorld Together's records from before rel-308 become their owners' quest sites once at start, a held or built-on tile keeps what holds it, and one the owner ended stays ended after a restart", () =>
            {
                string a = User("qm"), b = User("qn");
                int t1 = Tile(), t2 = Tile(), t3 = Tile();
                var now = DateTime.UtcNow;
                try
                {
                    World.QuestSiteStore.Replace(b, new[] { t2 }, null, null, now);
                    var rwt = new List<(string, int, int)> { (a, 0, t1), (a, 0, t2), (a, 0, t3), (a, 1, t1) };
                    var first = World.QuestSiteStore.AdoptRwtRecords(rwt, t => t == t3, now);
                    bool adopted = World.QuestSiteStore.ReservedBy(t1) == a && World.QuestSiteStore.ReservedBy(t1, 1) == a
                                   && World.QuestSiteStore.ReservedBy(t2) == b && World.QuestSiteStore.ReservedBy(t3) == null
                                   && first.Adopted == 2 && first.Held == 1 && first.Taken == 1;
                    // The owner's own list without the orbit one: that quest ended in the owner's game.
                    World.QuestSiteStore.Replace(a, new[] { t1 }, null, null, now);
                    bool saved = World.QuestSiteStore.SaveToDisk();
                    World.QuestSiteStore.LoadFromDisk();
                    var again = World.QuestSiteStore.AdoptRwtRecords(rwt, t => t == t3, now);
                    bool ended = saved && World.QuestSiteStore.ReservedBy(t1, 1) == null && World.QuestSiteStore.ReservedBy(t1) == a
                                 && World.QuestSiteStore.ReservedBy(t3) == null && again.Adopted == 0 && !again.Changed;
                    bool atStart = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Main_", "RunKmhBoot").Contains("AdoptRwtRecords");
                    bool ok = adopted && ended && atStart;
                    return (ok, $"adopted {first.Adopted}, kept by another player's {first.Held}, under a settlement {first.Taken} (want 2/1/1: {adopted}); "
                              + $"after the owner ended one and a restart: adopted {again.Adopted}, ended stays ended={ended}; runs at start={atStart}");
                }
                finally { World.QuestSiteStore.ClearForTest(a); World.QuestSiteStore.ClearForTest(b); World.QuestSiteStore.SaveToDisk(); }
            });

            Check("Quest sites: a login gets RimWorld Together's site records of its own player only, settlements stay, and the hooks sit on this build's login", () =>
            {
                System.Reflection.PropertyInfo dirProp = HarmonyLib.AccessTools.Property(typeof(Master), "WorldObjectsPath");
                System.Reflection.MethodBase list = World.Patch_RwtLogin_SiteRecords.Target(), login = World.Patch_RwtLogin_ForPlayer.Target();
                if (dirProp == null || list == null || login == null)
                    return (false, $"RWT shapes: folder {dirProp != null}, world-object list {list != null}, login data {login != null}");
                bool annotated = HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(World.Patch_RwtLogin_ForPlayer))
                                 && HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(World.Patch_RwtLogin_SiteRecords));
                bool sameCall = Maintenance.KmhIlReader.CallsMadeBy(login).Contains("GetAllWorldObjects");
                string a = User("qo"), b = User("qp");
                string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kmh-selftest-login-sites-" + Guid.NewGuid().ToString("N")), d0 = (string)dirProp.GetValue(null);
                System.IO.Directory.CreateDirectory(dir);
                var h = new HarmonyLib.Harmony("kmh.selftest.login-site-records");
                try
                {
                    h.CreateClassProcessor(typeof(World.Patch_RwtLogin_ForPlayer)).Patch();
                    h.CreateClassProcessor(typeof(World.Patch_RwtLogin_SiteRecords)).Patch();
                    dirProp.SetValue(null, dir);
                    string ext = SubProtocol.Patches.RwtPackets.Ext;
                    System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "21" + ext), "{\"Type\":1,\"Layer\":0,\"Tile\":21,\"Owner\":\"" + a + "\"}");
                    System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "22" + ext), "{\"Type\":1,\"Layer\":0,\"Tile\":22,\"Owner\":\"" + b + "\"}");
                    System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "23" + ext), "{\"Type\":0,\"Layer\":0,\"Tile\":23,\"Owner\":\"" + b + "\"}");
                    System.Reflection.MethodInfo pre = typeof(World.Patch_RwtLogin_ForPlayer).GetMethod("Prefix", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    System.Reflection.MethodInfo fin = typeof(World.Patch_RwtLogin_ForPlayer).GetMethod("Finalizer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    string Tiles(string user)
                    {
                        if (user != null)
                        {
                            var c = new ServerClient(null, null, createListener: false);
                            c.GetData<UserFile>(new UserFile { Username = user });
                            pre.Invoke(null, new object[] { c });
                        }
                        try
                        {
                            var got = new List<int>();
                            foreach (object o in (System.Collections.IEnumerable)list.Invoke(null, null))
                                got.Add(Convert.ToInt32(HarmonyLib.Traverse.Create(o).Property("Tile").GetValue()));
                            got.Sort();
                            return string.Join(",", got);
                        }
                        finally { if (user != null) fin.Invoke(null, new object[] { null }); }
                    }
                    string forA = Tiles(a), forB = Tiles(b), outside = Tiles(null);
                    bool ok = annotated && sameCall && forA == "21,23" && forB == "22,23" && outside == "21,22,23" && World.Patch_RwtLogin_ForPlayer.For == null;
                    return (ok, $"a's login lists [{forA}] (want 21,23), b's [{forB}] (want 22,23), outside a login [{outside}]; "
                              + $"the login reads the list itself={sameCall}; applied at boot={annotated}");
                }
                finally { h.UnpatchAll(h.Id); dirProp.SetValue(null, d0); System.IO.Directory.Delete(dir, true); }
            });
#endif

            return r;
        }
    }
}
