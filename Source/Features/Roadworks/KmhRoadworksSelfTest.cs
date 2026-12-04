using System.Collections.Generic;
using KMHServerAddon.Features.Roadworks.Dto;

namespace KMHServerAddon.Features.Roadworks
{
    // Must stay pure: the smoke test runs this against a live server.
    internal static class KmhRoadworksSelfTest
    {
        private static RoadTile T(int tile, int layer = 0) => new RoadTile { TileId = tile, LayerId = layer };

        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();

            r.Add(("Roadworks: a segment key is order-independent",
                   RoadKeys.For(T(10), T(99)) == RoadKeys.For(T(99), T(10)), RoadKeys.For(T(10), T(99))));

            r.Add(("Roadworks: layer is part of tile identity",
                   RoadKeys.For(T(10, 0), T(11, 0)) != RoadKeys.For(T(10, 1), T(11, 1)),
                   "a bare tile id would conflate layers"));
            r.Add(("Roadworks: same number on different layers is not the same tile",
                   T(10, 0).Key != T(10, 1).Key, ""));

            // Tile ids are identifiers, not coordinates, so a numerically distant pair must key like any other.
            r.Add(("Roadworks: numerically distant tiles key normally",
                   RoadKeys.For(T(69), T(99109)) != null
                   && RoadKeys.For(T(69), T(99109)) == RoadKeys.For(T(99109), T(69)), ""));

            r.Add(("Roadworks: a self-loop is not a segment",
                   !RoadKeys.IsWellFormed(T(10), T(10)) && RoadKeys.IsWellFormed(T(10), T(11)), ""));
            r.Add(("Roadworks: an invalid endpoint is refused",
                   !RoadKeys.IsWellFormed(T(-1), T(11)) && !RoadKeys.IsWellFormed(null, T(11)), ""));

            r.Add(("Roadworks: tiers normalize, unknown falls to Trail",
                   RoadTiers.Normalize("__kmh_not_a_tier__") == RoadTiers.Trail
                   && RoadTiers.Normalize("HIGHWAY") == RoadTiers.Highway
                   && RoadTiers.Normalize(null) == RoadTiers.Trail, "unknown must not become a premium tier"));
            r.Add(("Roadworks: cost and work rise with tier",
                   RoadTiers.SilverPerSegment(RoadTiers.Trail) < RoadTiers.SilverPerSegment(RoadTiers.Road)
                   && RoadTiers.SilverPerSegment(RoadTiers.Road) < RoadTiers.SilverPerSegment(RoadTiers.Highway)
                   && RoadTiers.WorkPerSegment(RoadTiers.Highway) > RoadTiers.WorkPerSegment(RoadTiers.Trail), ""));

            r.Add(("Roadworks: tier display names are the KMH ladder",
                   RoadTiers.DisplayName(RoadTiers.Trail) == "Trail"
                   && RoadTiers.DisplayName(RoadTiers.Road) == "Road"
                   && RoadTiers.DisplayName(RoadTiers.Highway) == "Highway", ""));

            var route = new List<RoadTile> { T(1), T(2), T(3), T(4) };
            var built = new HashSet<string>(System.StringComparer.Ordinal) { RoadKeys.For(T(2), T(3)) };
            var newSegs = RoadworksStore.BuildableSegments(route, built);
            r.Add(("Roadworks: an already-built portion is not charged again",
                   newSegs.Count == 2, $"{newSegs.Count} of 3 segments are new"));
            r.Add(("Roadworks: a route that is fully built costs nothing",
                   RoadworksStore.BuildableSegments(route,
                       new HashSet<string>(System.StringComparer.Ordinal)
                       { RoadKeys.For(T(1),T(2)), RoadKeys.For(T(2),T(3)), RoadKeys.For(T(3),T(4)) }).Count == 0, ""));
            r.Add(("Roadworks: a route doubling back counts a segment once",
                   RoadworksStore.BuildableSegments(new List<RoadTile> { T(1), T(2), T(1) }, null).Count == 1, ""));
            r.Add(("Roadworks: a self-loop in a route is skipped",
                   RoadworksStore.BuildableSegments(new List<RoadTile> { T(1), T(1), T(2) }, null).Count == 1, ""));

            r.Add(("Roadworks: active projects are capped by site tier",
                   RoadworksStore.MaxActiveProjectsForTier(1) == 1
                   && RoadworksStore.MaxActiveProjectsForTier(2) == 2
                   && RoadworksStore.MaxActiveProjectsForTier(3) == 3
                   && RoadworksStore.MaxActiveProjectsForTier(9) == 3, ""));

            r.Add(("Roadworks: a Tier 1 site builds Trail only",
                   RoadTiers.AllowedAtSiteTier(RoadTiers.Trail, 1)
                   && !RoadTiers.AllowedAtSiteTier(RoadTiers.Road, 1)
                   && !RoadTiers.AllowedAtSiteTier(RoadTiers.Highway, 1), ""));
            r.Add(("Roadworks: a Tier 2 site adds Road but not Highway",
                   RoadTiers.AllowedAtSiteTier(RoadTiers.Road, 2)
                   && !RoadTiers.AllowedAtSiteTier(RoadTiers.Highway, 2), ""));
            r.Add(("Roadworks: a Tier 3 site builds the whole ladder",
                   RoadTiers.AllowedAtSiteTier(RoadTiers.Highway, 3)
                   && RoadTiers.AllowedAtSiteTier(RoadTiers.Highway, 9), "a higher tier than exists still caps at Highway"));
            r.Add(("Roadworks: a garbage tier reads as Trail, not as unrestricted",
                   RoadTiers.AllowedAtSiteTier("__kmh_not_a_tier__", 1)
                   && RoadTiers.RankOf("__kmh_not_a_tier__") == 1, ""));
            r.Add(("Roadworks: a site tier of zero or below still builds Trail",
                   RoadTiers.AllowedAtSiteTier(RoadTiers.Trail, 0)
                   && !RoadTiers.AllowedAtSiteTier(RoadTiers.Road, 0), "a malformed tier must not lock a site out entirely"));

            const string road = "roadworks";
            r.Add(("Roadworks: the owner of a Tier 3 Roadworks site may build Highway",
                   RoadworksStore.SiteRefusalFor(true, true, road, 3, "ada", RoadTiers.Highway) == null, ""));
            r.Add(("Roadworks: another player may not build from your site",
                   RoadworksStore.SiteRefusalFor(true, false, road, 3, "Borys", RoadTiers.Trail) == "That isn't your site.", ""));
            r.Add(("Roadworks: a caller with no name may not build",
                   RoadworksStore.SiteRefusalFor(true, true, road, 3, "", RoadTiers.Trail) != null,
                   "a blank caller must fail even when the site says manageable"));
            r.Add(("Roadworks: a non-Roadworks site cannot build roads",
                   RoadworksStore.SiteRefusalFor(true, true, "quarry", 3, "Ada", RoadTiers.Trail)
                       == "Only a Roadworks site can build roads.", ""));
            r.Add(("Roadworks: a tile with no site is refused",
                   RoadworksStore.SiteRefusalFor(false, false, "", 0, "Ada", RoadTiers.Trail) == "No site on that tile.", ""));
            r.Add(("Roadworks: a Tier 1 site is refused a Highway",
                   (RoadworksStore.SiteRefusalFor(true, true, road, 1, "Ada", RoadTiers.Highway) ?? "").Contains("cannot build"),
                   "the tier comes from the site, not from the request"));

            var personal = new Sites.Dto.SiteEntry
            { OwnerKind = Sites.Dto.SiteEntry.OwnerPlayer, OwnerUsername = "Ada", Archetype = road };
            var guildSite = new Sites.Dto.SiteEntry
            { OwnerKind = Sites.Dto.SiteEntry.OwnerGuildKind, OwnerUsername = "", ControllingGuild = "Wardens", Archetype = road };
            var neutral = new Sites.Dto.SiteEntry
            { OwnerKind = Sites.Dto.SiteEntry.OwnerNeutral, OwnerUsername = "", Archetype = road };

            r.Add(("Roadworks: a personal site answers to its owner and nobody else",
                   Sites.SiteOwnership.CanManage(personal, "ada")
                   && !Sites.SiteOwnership.CanManage(personal, "Borys"), "owner match is case-insensitive"));
            r.Add(("Roadworks: a guild site is never manageable through an empty owner name",
                   !Sites.SiteOwnership.CanManage(guildSite, ""),
                   "a guild site leaves OwnerUsername blank, so a name comparison must not decide"));
            r.Add(("Roadworks: a neutral or system location answers to nobody",
                   !Sites.SiteOwnership.CanManage(neutral, "Ada")
                   && !Sites.SiteOwnership.CanManage(neutral, ""), ""));
            r.Add(("Roadworks: a guild site refuses a caller whose current guild does not control it",
                   !Sites.SiteOwnership.CanManage(guildSite, "__kmh_no_such_player__"),
                   "membership is read live, so leaving the guild removes access on the next call"));

            r.Add(("Roadworks: reserved escrow reads zero for a player with no project",
                   RoadworksStore.ReservedSilverFor("__kmh_no_such_player__") == 0
                   && RoadworksStore.ReservedSilverFor("") == 0, ""));

            // Settled fixtures keep spent != reserved, or the subtraction alone gives 0 and the state rule goes untested.
            RoadProject building  = new RoadProject { State = RoadProject.StateBuilding,  EscrowSilver = 300, EscrowSilverSpent = 100 };
            RoadProject done      = new RoadProject { State = RoadProject.StateComplete,  EscrowSilver = 300, EscrowSilverSpent = 100 };
            RoadProject cancelled = new RoadProject { State = RoadProject.StateCancelled, EscrowSilver = 300, EscrowSilverSpent = 100 };
            r.Add(("Roadworks: a building project owes back only what it has not spent",
                   RoadworksStore.UnspentEscrow(building) == 200, ""));
            r.Add(("Roadworks: a settled project owes nothing even with escrow left over",
                   RoadworksStore.UnspentEscrow(done) == 0 && RoadworksStore.UnspentEscrow(cancelled) == 0
                   && RoadworksStore.UnspentEscrow(null) == 0, "a settled project cannot be cancelled, so nothing comes back"));
            r.Add(("Roadworks: escrow spent past its reservation never goes negative",
                   RoadworksStore.UnspentEscrow(new RoadProject
                   { State = RoadProject.StateBuilding, EscrowSilver = 100, EscrowSilverSpent = 250 }) == 0, ""));

            var mixed = new List<RoadProject>
            {
                new RoadProject { Id = 1, OwnerUsername = "Ada",   State = RoadProject.StateBuilding,  EscrowSilver = 300, EscrowSilverSpent = 100 },
                new RoadProject { Id = 2, OwnerUsername = "ada",   State = RoadProject.StateBuilding,  EscrowSilver = 50,  EscrowSilverSpent = 0   },
                new RoadProject { Id = 3, OwnerUsername = "Ada",   State = RoadProject.StateComplete,  EscrowSilver = 300, EscrowSilverSpent = 100 },
                new RoadProject { Id = 4, OwnerUsername = "Borys", State = RoadProject.StateBuilding,  EscrowSilver = 900, EscrowSilverSpent = 0   },
            };
            var (purgeIds, purgeBurn) = RoadworksStore.PurgeSelection(mixed, "ADA");
            r.Add(("Roadworks: a purge takes the owner's projects whatever the case of their name",
                   purgeIds.Count == 3 && !purgeIds.Contains(4), $"{purgeIds.Count} project(s), ids {string.Join(",", purgeIds)}"));
            r.Add(("Roadworks: a purge burns only unspent escrow, and none of another player's",
                   purgeBurn == 250, $"burned {purgeBurn}, expected 250 (200 + 50, settled project owes nothing)"));
            r.Add(("Roadworks: purging an unknown owner takes nothing",
                   RoadworksStore.PurgeSelection(mixed, "__kmh_no_such_player__").ids.Count == 0
                   && RoadworksStore.PurgeSelection(null, "Ada").ids.Count == 0, ""));

            var owned = new List<RoadProject>
            {
                new RoadProject { Id = 1, OwnerUsername = "Ada",   State = RoadProject.StateBuilding, EscrowSilver = 300, EscrowSilverSpent = 100 },
                new RoadProject { Id = 2, OwnerUsername = "ada",   State = RoadProject.StateBuilding, EscrowSilver = 50 },
                new RoadProject { Id = 3, OwnerUsername = "Borys", State = RoadProject.StateBuilding, EscrowSilver = 900 },
            };
            List<Dto.RoadProjectDto> mine = RoadworksStore.ProjectsForSnapshot(owned, "ADA");
            bool leaked = false; long unspent = 0;
            foreach (Dto.RoadProjectDto d in mine) { if (d.Id == 3) leaked = true; unspent += d.EscrowUnspent; }
            r.Add(("Roadworks: a snapshot carries only the caller's own projects",
                   mine.Count == 2 && !leaked, $"{mine.Count} project(s) for Ada, another player's leaked: {leaked}"));
            r.Add(("Roadworks: escrow shown is the caller's unspent, not their whole reservation",
                   unspent == 250, $"{unspent}, expected 250"));
            r.Add(("Roadworks: an unknown or blank caller gets no projects",
                   RoadworksStore.ProjectsForSnapshot(owned, "__kmh_no_such_player__").Count == 0
                   && RoadworksStore.ProjectsForSnapshot(owned, "").Count == 0, ""));

            owned[0].Route = new List<RoadTile> { new RoadTile { LayerId = 0, TileId = 11 }, new RoadTile { LayerId = 0, TileId = 12 }, new RoadTile { LayerId = 1, TileId = 13 } };
            owned[2].Route = new List<RoadTile> { new RoadTile { LayerId = 0, TileId = 91 }, new RoadTile { LayerId = 0, TileId = 92 } };
            List<Dto.RoadProjectDto> routed = RoadworksStore.ProjectsForSnapshot(owned, "Ada");
            Dto.RoadProjectDto first = routed.Find(d => d.Id == 1);
            string sent = first == null ? "none" : string.Join(",", first.RouteTiles) + " / " + string.Join(",", first.RouteLayers);
            r.Add(("Roadworks: the owner's snapshot carries each planned route tile for tile, layers included, and nobody else's",
                   sent == "11,12,13 / 0,0,1" && !routed.Exists(d => d.RouteTiles.Contains(91))
                   && routed.Find(d => d.Id == 2)?.RouteTiles.Count == 0, $"route {sent}"));

            var network = new List<RoadSegment>
            {
                new RoadSegment { A = T(1), B = T(2), Tier = RoadTiers.Highway },
                new RoadSegment { A = T(2), B = T(3), Tier = RoadTiers.Trail },
            };
            r.Add(("Roadworks: every road segment is world-visible",
                   RoadworksStore.SegmentsForSnapshot(network, true).Count == 2, ""));
            r.Add(("Roadworks: turning Roadworks off withholds every segment",
                   RoadworksStore.SegmentsForSnapshot(network, false).Count == 0,
                   "clients withdraw the roads they applied; the store still holds them, so it is reversible"));

            Dto.RoadworksSnapshot snap = RoadworksStore.BuildSnapshotFor("__kmh_no_such_player__");
            bool pricedAll = true;
            foreach (string tier in RoadTiers.All)
                if (!snap.SilverPerSegment.ContainsKey(tier)) pricedAll = false;
            r.Add(("Roadworks: the snapshot quotes a price for every tier",
                   pricedAll && snap.SilverPerSegment.Count == RoadTiers.All.Length,
                   $"{snap.SilverPerSegment.Count} of {RoadTiers.All.Length} tier(s) priced"));
            r.Add(("Roadworks: a player with no projects gets none and no escrow",
                   snap.Projects.Count == 0 && snap.EscrowSilver == 0, ""));
            r.Add(("Roadworks: the snapshot carries the route limit the server will enforce",
                   snap.MaxRouteSegments == Economy.EconomyConfig.Current.Roadworks.MaxSegmentsPerProject,
                   "a client that quotes a different limit builds routes the server rejects"));

            Dto.RoadworksSnapshot a1 = RoadworksStore.BuildSnapshotFor("__kmh_no_such_player__");
            Dto.RoadworksSnapshot a2 = RoadworksStore.BuildSnapshotFor("__kmh_other_player__");
            r.Add(("Roadworks: two players in one broadcast share one segment list",
                   ReferenceEquals(a1.Segments, a2.Segments),
                   "rebuilding the whole network per recipient is what this avoids"));
            r.Add(("Roadworks: a shared segment list still reports the real network",
                   a1.Segments.Count == RoadworksStore.SegmentsForSnapshot(
                       RoadworksStore.SegmentsForTest(), a1.AllowRoadworks).Count,
                   $"{a1.Segments.Count} shared vs {RoadworksStore.SegmentsForTest().Count} held"));
            // Sharing is safe only while a change throws the copy away; a never-invalidated cache passes the check above.
            RoadworksStore.BumpRevisionForTest();
            Dto.RoadworksSnapshot a3 = RoadworksStore.BuildSnapshotFor("__kmh_no_such_player__");
            r.Add(("Roadworks: a change to the network throws the shared list away",
                   !ReferenceEquals(a1.Segments, a3.Segments) && a3.Segments.Count == a1.Segments.Count,
                   "a shared list that outlives a revision would hand clients a road map that no longer exists"));

            string churner = "selftest_road_" + System.Guid.NewGuid().ToString("N").Substring(0, 8);
            var ids = new List<long>();
            try
            {
                long baseId = 900_000_000 + new System.Random().Next(1, 1_000_000) * 100L;
                long segRev = RoadworksStore.SegmentsRevision;
                for (int i = 0; i < RoadworksStore.KeepFinishedPerOwner + 3; i++)
                {
                    var p = new RoadProject { Id = baseId + i, OwnerUsername = churner, State = RoadProject.StateCancelled, UpdatedUtcTicks = i + 1 };
                    RoadworksStore.InsertProjectForTest(p); ids.Add(p.Id);
                }
                var active = new RoadProject { Id = baseId + 99, OwnerUsername = churner, State = RoadProject.StateBuilding, UpdatedUtcTicks = 0 };
                RoadworksStore.InsertProjectForTest(active); ids.Add(active.Id);
                int pruned = RoadworksStore.PruneFinished();
                bool oldestGone = RoadworksStore.ProjectForTest(baseId) == null && RoadworksStore.ProjectForTest(baseId + 2) == null;
                bool newestKept = RoadworksStore.ProjectForTest(baseId + RoadworksStore.KeepFinishedPerOwner + 2) != null
                               && RoadworksStore.ProjectForTest(baseId + 3) != null && RoadworksStore.ProjectForTest(active.Id) != null;
                bool quiet = RoadworksStore.SegmentsRevision == segRev
                          && KMHServerAddon.Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Roadworks.RoadworksHandler", "BroadcastSnapshot").Contains("get_SegmentsRevision")
                          && KMHServerAddon.Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Roadworks.RoadworksStore", "CancelCore").Contains("PruneFinished");
                r.Add(("Roadworks: finished projects past the kept few are pruned, and a project change is not a world-wide broadcast",
                       pruned >= 3 && oldestGone && newestKept && quiet, $"pruned={pruned} oldestGone={oldestGone} newestAndActiveKept={newestKept} segmentsQuiet={quiet}"));
            }
            finally { foreach (long id in ids) RoadworksStore.RemoveForTest(id, new string[0]); }

            {
                string tag = System.Guid.NewGuid().ToString("N").Substring(0, 8);
                string siteOwner = "selftest_rdown_" + tag, kicked = "selftest_rdkick_" + tag, other = "selftest_rdoth_" + tag;
                const int roadTile = 987_321;
                long baseId = 950_000_000 + new System.Random().Next(1, 1_000_000) * 10L;
                long ownersRoad = baseId, theirs = baseId + 1, adminStopped = baseId + 2;
                try
                {
                    Sites.SiteStore.InsertSiteForTest(roadTile, siteOwner, 3);
                    foreach ((long id, string who) in new[] { (ownersRoad, siteOwner), (theirs, kicked), (adminStopped, other) })
                        RoadworksStore.InsertProjectForTest(new RoadProject { Id = id, OwnerUsername = who, SiteTile = roadTile, State = RoadProject.StateBuilding, EscrowSilver = 100 });
                    bool strangerRefused = !RoadworksStore.CancelProjectAsSiteAdmin(kicked, ownersRoad, Sites.SiteStore.CanAdministerTile, out _, out _);
                    bool adminCancels = RoadworksStore.CancelProjectAsSiteAdmin(siteOwner, adminStopped, Sites.SiteStore.CanAdministerTile, out int toOther, out _)
                                     && toOther == 100 && Treasury.TreasuryStore.GetPersonalSilver(other) == 100;
                    RoadworksStore.CancelUnmanaged(Sites.SiteStore.CanManageTile);
                    bool kickedStopped = RoadworksStore.ProjectForTest(theirs)?.State == RoadProject.StateCancelled
                                      && Treasury.TreasuryStore.GetPersonalSilver(kicked) == 100
                                      && RoadworksStore.ProjectForTest(ownersRoad)?.State == RoadProject.StateBuilding;
                    Sites.SiteStore.RemoveSiteForTest(roadTile);
                    RoadworksStore.CancelUnmanaged(Sites.SiteStore.CanManageTile);
                    bool removedStopped = RoadworksStore.ProjectForTest(ownersRoad)?.State == RoadProject.StateCancelled;
                    // The owner's own refusal reaches them; the site-admin path is only for someone else's road.
                    string told = null;
                    var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                    try
                    {
                        SubProtocol.KmhRouter.OutboundForTest = (cl, kind, data) => { if (kind == SubProtocol.KmhProtocol.Kind.Notice) told = Newtonsoft.Json.JsonConvert.SerializeObject(data); };
                        var owner = new ServerClient(null, null, createListener: false);
                        owner.GetData<UserFile>(new UserFile { Username = siteOwner });
                        typeof(RoadworksHandler).GetMethod("OnCancel", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                            .Invoke(null, new object[] { owner, new SubProtocol.KmhEnvelope(SubProtocol.KmhProtocol.Kind.RoadworksCancel, new { project_id = ownersRoad }) });
                    }
                    finally { SubProtocol.KmhRouter.OutboundForTest = hadOut; }
                    removedStopped = removedStopped && told != null && told.Contains("isn't active");
                    bool wired = KMHServerAddon.Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Sites.SiteStore", "RunRewardCycle").Contains("CancelUnmanaged")
                              && KMHServerAddon.Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Sites.SiteStore", "Cancel").Contains("CancelUnmanaged")
                              && KMHServerAddon.Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Roadworks.RoadworksHandler", "OnCancel").Contains("CancelProjectAsSiteAdmin");
                    bool ok = strangerRefused && adminCancels && kickedStopped && removedStopped && wired;
                    r.Add(("Roadworks: a road whose owner no longer manages its site is stopped and refunded, and a site's administrator may stop one",
                           ok, $"strangerRefused={strangerRefused} adminCancelsRefundsOwner={adminCancels} kickedStopped={kickedStopped} "
                             + $"removedSiteStopped={removedStopped} wired={wired}"));
                }
                finally
                {
                    Sites.SiteStore.RemoveSiteForTest(roadTile);
                    foreach (long id in new[] { ownersRoad, theirs, adminStopped }) RoadworksStore.RemoveForTest(id, new string[0]);
                    foreach (string u in new[] { siteOwner, kicked, other }) Treasury.TreasuryStore.PurgeOwnerForTest(u);
                }
            }

            {
                string tag = System.Guid.NewGuid().ToString("N").Substring(0, 8);
                string admin = "selftest_rdadm_" + tag, builder = "selftest_rdbld_" + tag;
                const int adminTile = 987_322, goneTile = 987_323;
                long baseId = 960_000_000 + new System.Random().Next(1, 1_000_000) * 10L;
                long adminRoad = baseId, goneRoad = baseId + 1;
                var roadEvents = new List<KMH.Sdk.Server.Events.SiteChangedEvent>();
                System.Action<KMH.Sdk.Server.Events.SiteChangedEvent> onSite = e => { if (e?.Reason == "road_cancelled") lock (roadEvents) roadEvents.Add(e); };
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                Extensibility.KmhEventBus.Instance.SiteChanged += onSite;
                try
                {
                    Sites.SiteStore.InsertSiteForTest(adminTile, admin, 3);
                    Sites.SiteStore.InsertSiteForTest(goneTile, builder, 3);
                    RoadworksStore.InsertProjectForTest(new RoadProject { Id = adminRoad, OwnerUsername = builder, SiteTile = adminTile, State = RoadProject.StateBuilding, EscrowSilver = 100 });
                    RoadworksStore.InsertProjectForTest(new RoadProject { Id = goneRoad, OwnerUsername = builder, SiteTile = goneTile, State = RoadProject.StateBuilding, EscrowSilver = 50 });
                    string adminTold = null;
                    SubProtocol.KmhRouter.OutboundForTest = (cl, kind, data) => { if (kind == SubProtocol.KmhProtocol.Kind.Notice) adminTold = Newtonsoft.Json.JsonConvert.SerializeObject(data); };
                    var adminClient = new ServerClient(null, null, createListener: false);
                    adminClient.GetData<UserFile>(new UserFile { Username = admin });
                    typeof(RoadworksHandler).GetMethod("OnCancel", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                        .Invoke(null, new object[] { adminClient, new SubProtocol.KmhEnvelope(SubProtocol.KmhProtocol.Kind.RoadworksCancel, new { project_id = adminRoad }) });
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    int boards = RoadworksHandler.BroadcastsForTest;
                    var removed = Sites.SiteStore.Cancel(builder, goneTile);
                    bool boardRefreshed = removed.ok && RoadworksStore.ProjectForTest(goneRoad)?.State == RoadProject.StateCancelled
                                       && RoadworksHandler.BroadcastsForTest > boards;

                    List<string> owners;
                    lock (roadEvents) owners = roadEvents.FindAll(e => e.Tile == adminTile || e.Tile == goneTile).ConvertAll(e => e.OwnerUsername);
                    bool ownerNamed = owners.Count == 2 && owners.TrueForAll(o => o == builder);
                    int notices = Notifications.NotificationStore.PeekForUser(builder).FindAll(n => n.Title == "Road project stopped").Count;
                    bool adminWording = adminTold != null && adminTold.Contains("refunded to " + builder);
                    r.Add(("Roadworks: a cancelled road's site event names the road's owner, whoever stopped it",
                           ownerNamed, $"event owners=[{string.Join(", ", owners)}] (expected {builder} twice)"));
                    r.Add(("Roadworks: a road stopped by a site administrator or by the server is announced to its owner, and the administrator is told whose silver it was",
                           notices == 2 && adminWording, $"ownerNotices={notices} (expected 2) adminTold={adminTold ?? "nothing"}"));
                    r.Add(("Roadworks: removing a site refreshes the roadworks board when it stops roads on it",
                           boardRefreshed, $"siteRemoved={removed.ok} roadCancelled={RoadworksStore.ProjectForTest(goneRoad)?.State} broadcasts={RoadworksHandler.BroadcastsForTest - boards}"));
                }
                finally
                {
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Extensibility.KmhEventBus.Instance.SiteChanged -= onSite;
                    Sites.SiteStore.RemoveSiteForTest(adminTile); Sites.SiteStore.RemoveSiteForTest(goneTile);
                    foreach (long id in new[] { adminRoad, goneRoad }) RoadworksStore.RemoveForTest(id, new string[0]);
                    foreach (string u in new[] { admin, builder }) { Treasury.TreasuryStore.PurgeOwnerForTest(u); Notifications.NotificationStore.ClearUser(u); }
                }
            }

            var s = new RoadNetworkState();
            r.Add(("Roadworks: a new network is empty and at revision 0",
                   s.Segments.Count == 0 && s.Projects.Count == 0 && s.Revision == 0 && s.NextProjectId == 1, ""));

            return r;
        }
    }
}
