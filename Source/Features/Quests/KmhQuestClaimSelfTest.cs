using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KMHServerAddon.Features.Quests.Dto;
using KMHServerAddon.Features.Treasury;

namespace KMHServerAddon.Features.Quests
{
    // A bounty is escrowed silver, so a wrong-player claim or a double release is a value defect, not a fairness one.
    internal static class KmhQuestClaimSelfTest
    {
        private static string User(string tag) => $"selftest_q{tag}_" + Guid.NewGuid().ToString("N").Substring(0, 8);

        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe) => Diagnostics.KmhSelfTestResult.Check(r, name, probe);

            // A silent seed failure would leave every check below passing against an empty vault.
            long PostBounty(string poster, int silver)
            {
                if (!TreasuryStore.DepositSilver(poster, silver, "selftest seed")) return 0;
                return QuestStore.PostDraft(poster, new QuestEntry
                {
                    Kind = QuestEntry.KindBounty,
                    Title = "selftest bounty",
                    Description = "selftest",
                    BountySilver = silver,
                }, 24, out _);
            }

            void Cleanup(params string[] users)
            {
                foreach (string u in users) { QuestStore.PurgePoster(u); TreasuryStore.PurgeOwnerForTest(u); }
            }

            Check("Quest: a stored quest with no bounty-items list still copies onto the board", () =>
            {
                QuestEntry copy = QuestStore.CopyForTest(new QuestEntry { Id = -1, BountyItems = null });
                bool ok = copy != null && copy.BountyItems != null && copy.BountyItems.Count == 0;
                return (ok, ok ? "copied with an empty list" : "copy lost its list");
            });

            Check("Quest: a poster cannot claim their own quest", () =>
            {
                string poster = User("p");
                long id = PostBounty(poster, 100);
                if (id == 0) return (false, "could not post");
                bool refused = !QuestStore.Claim(poster, id);
                Cleanup(poster);
                return (refused, refused ? "self-claim refused" : "A POSTER CAN CLAIM THEIR OWN BOUNTY");
            });

            Check("Quest: only the player who claimed it may submit", () =>
            {
                string poster = User("p"), claimer = User("c"), thief = User("t");
                long id = PostBounty(poster, 150);
                if (id == 0) return (false, "could not post");
                if (!QuestStore.Claim(claimer, id)) return (false, "claim failed");

                bool thiefRefused = !QuestStore.Submit(thief, id, out _);
                bool posterRefused = !QuestStore.Submit(poster, id, out _);
                bool claimerOk = QuestStore.Submit(claimer, id, out _);

                Cleanup(poster, claimer, thief);
                bool ok = thiefRefused && posterRefused && claimerOk;
                return (ok, ok ? "another player and the poster are both refused; the claimer succeeds"
                              : $"strangerRefused={thiefRefused}, posterRefused={posterRefused}, claimerOk={claimerOk} "
                                + "- ANOTHER PLAYER CAN COMPLETE A CLAIMED QUEST");
            });

            Check("Quest: only the claimer may abandon, and only the poster may cancel or approve", () =>
            {
                string poster = User("p"), claimer = User("c"), other = User("o");
                long id = PostBounty(poster, 120);
                if (id == 0) return (false, "could not post");

                bool otherCancel = !QuestStore.Cancel(other, id);
                if (!QuestStore.Claim(claimer, id)) return (false, "claim failed");
                bool otherAbandon = !QuestStore.Abandon(other, id, out _);
                bool posterAbandon = !QuestStore.Abandon(poster, id, out _);
                if (!QuestStore.Submit(claimer, id, out _)) return (false, "submit failed");
                bool otherApprove = !QuestStore.Approve(other, id, out _);
                bool claimerApprove = !QuestStore.Approve(claimer, id, out _);
                bool posterApprove = QuestStore.Approve(poster, id, out _);

                Cleanup(poster, claimer, other);
                bool ok = otherCancel && otherAbandon && posterAbandon && otherApprove && claimerApprove && posterApprove;
                return (ok, ok ? "cancel is the poster's, abandon the claimer's, approve the poster's"
                              : $"strangerCancel={otherCancel}, strangerAbandon={otherAbandon}, posterAbandon={posterAbandon}, "
                                + $"strangerApprove={otherApprove}, claimerApprove={claimerApprove}, posterApprove={posterApprove}");
            });

            Check("Quest: approving twice pays the bounty once", () =>
            {
                string poster = User("p"), claimer = User("c");
                long id = PostBounty(poster, 400);
                if (id == 0) return (false, "could not post");
                if (!QuestStore.Claim(claimer, id)) return (false, "claim failed");
                if (!QuestStore.Submit(claimer, id, out _)) return (false, "submit failed");

                long before = TreasuryStore.GetPersonalSilver(claimer);
                bool first = QuestStore.Approve(poster, id, out _);
                long afterFirst = TreasuryStore.GetPersonalSilver(claimer);
                bool second = QuestStore.Approve(poster, id, out _);
                long afterSecond = TreasuryStore.GetPersonalSilver(claimer);

                Cleanup(poster, claimer);
                bool ok = first && !second && afterFirst - before == 400 && afterSecond == afterFirst;
                return (ok, ok ? "400 paid once; the repeat is refused and pays nothing"
                              : $"first={first}, secondRefused={!second}, paid={afterFirst - before}, "
                                + $"afterRepeat={afterSecond - afterFirst}");
            });

            // A delivery completes inside Submit, so its state guard is all that stops one escrowed bounty paying twice.
            Check("Quest: submitting a delivered quest twice takes the goods and pays the bounty once", () =>
            {
                string poster = User("dp"), claimer = User("dc");
                const int Bounty = 500, Qty = 6;
                if (!TreasuryStore.DepositSilver(poster, Bounty, "selftest seed")) return (false, "seed poster");
                if (!TreasuryStore.DepositItem(claimer, "Steel", Qty * 2, "selftest seed")) return (false, "seed claimer");

                long id = QuestStore.PostDraft(poster, new QuestEntry
                {
                    Kind = QuestEntry.KindDeliverItem,
                    Title = "selftest delivery",
                    Description = "selftest",
                    BountySilver = Bounty,
                    TargetItemDefName = "Steel",
                    TargetItemQty = Qty,
                }, 24, out string why);
                if (id == 0) return (false, "post: " + why);
                if (!QuestStore.Claim(claimer, id)) return (false, "claim failed");

                long silverBefore = TreasuryStore.GetPersonalSilver(claimer);
                int itemsBefore = SteelHeld(claimer);

                bool first = QuestStore.Submit(claimer, id, out _);
                long silverOnce = TreasuryStore.GetPersonalSilver(claimer);
                int itemsOnce = SteelHeld(claimer);

                bool second = QuestStore.Submit(claimer, id, out _);
                long silverTwice = TreasuryStore.GetPersonalSilver(claimer);
                int itemsTwice = SteelHeld(claimer);

                Cleanup(poster, claimer);
                bool ok = first && !second
                       && silverOnce - silverBefore == Bounty && silverTwice == silverOnce
                       && itemsBefore - itemsOnce == Qty && itemsTwice == itemsOnce;
                return (ok, ok ? $"{Bounty} paid once and {Qty} taken once; the repeat is refused"
                              : $"first={first}, secondRefused={!second}, paid={silverOnce - silverBefore}, "
                                + $"paidAgain={silverTwice - silverOnce}, took={itemsBefore - itemsOnce}, "
                                + $"tookAgain={itemsOnce - itemsTwice}");
            });

            Items.KmhThingPayload Wood(int id) => new()
            {
                DefName = "WoodLog", DisplayLabel = "Wood", StackCount = 75, Splittable = true,
                HitPoints = 150, MaxHitPoints = 150, Fidelity = Items.KmhThingPayload.FidelityFull,
                ScribeXml = $"<kmhthing><t Class=\"ThingWithComps\"><def>WoodLog</def><id>WoodLog{id}</id>"
                    + $"<pos>({id}, 0, 2)</pos><health>150</health><stackCount>75</stackCount></t></kmhthing>"
            };

            Check("Quest: combined site and saved wood moves once, with one entry per kind on both sides", () =>
            {
                string from = User("cw"), to = User("pw"), marker = Guid.NewGuid().ToString("N");
                const string note = "mixed delivery";
                try
                {
                    var wood = Enumerable.Range(1, 5).Select(Wood).ToList();
                    if (!TreasuryStore.DepositItem(from, "WoodLog", 40) || TreasuryStore.DepositPayloads(from, wood) != 375)
                        return (false, "seed");
                    bool Move(int qty, int quality) => TreasuryStore.HandOverMatchingOnce(from, to, "WoodLog", quality,
                        qty, marker, note, out _, out _, out _);
                    if (Move(416, 0) || Move(400, 1)) return (false, "accepted a short or under-quality delivery");
                    using (Persistence.JsonFileStore.FailWritesForTest(p => Persistence.KmhDataPaths.IsTreasuryStorePath(p) ? "selftest" : null))
                        if (Move(400, 0)) return (false, "accepted a failed write");
                    if (TreasuryStore.KnowsHandOver(marker) || TreasuryStore.UnitsOfForTest(from, "WoodLog") != 40
                        || TreasuryStore.StoredPayloadsForTest(from).Count != 5 || TreasuryStore.HasVaultForTest(TreasuryStore.PersonalKeyFor(to)))
                        return (false, "a refused move changed a vault or stamped the marker");

                    if (!Move(400, 0) || !TreasuryStore.HandOverMatchingOnce(from, to, "WoodLog", 0, 400, marker, note,
                        out bool replay, out var keys, out var payloads) || !replay || keys.Count != 0 || payloads.Count != 0)
                        return (false, "retry did not resolve exactly once");
                    bool History(string owner, string kind)
                    {
                        var rows = TreasuryStore.GetSnapshotFor(owner).RecentTransactions.Where(t => t.Note == note).ToList();
                        return rows.Count == 2 && rows.All(t => t.Kind == kind)
                            && rows.Any(t => t.Amount == 25 && t.ItemDefName == "WoodLog")
                            && rows.Any(t => t.Amount == 375 && t.ItemDefName == "375x Wood");
                    }
                    bool ok = TreasuryStore.UnitsOfForTest(from, "WoodLog") == 15 && TreasuryStore.UnitsOfForTest(to, "WoodLog") == 25
                        && TreasuryStore.StoredPayloadsForTest(from).Count == 0
                        && TreasuryStore.StoredPayloadsForTest(to).Select(p => p.ScribeXml).SequenceEqual(wood.Select(p => p.ScribeXml))
                        && History(from, "withdraw") && History(to, "deposit");
                    return (ok, ok ? "25 compact and 375 saved" : "counts, originals or history differ");
                }
                finally { TreasuryStore.ForgetHandOver(marker); Cleanup(from, to); }
            });

            Check("Quest: compact-only and saved-only deliveries still prefer one source when it suffices", () =>
            {
                string from = User("ws"), to = User("wr"), a = Guid.NewGuid().ToString("N"), b = Guid.NewGuid().ToString("N");
                try
                {
                    if (!TreasuryStore.DepositItem(from, "WoodLog", 50) || TreasuryStore.DepositPayloads(from, new() { Wood(1), Wood(2) }) != 150)
                        return (false, "seed");
                    bool ok = TreasuryStore.HandOverMatchingOnce(from, to, "WoodLog", 0, 25, a, "", out _, out var keys, out var saved)
                        && keys.Single().Value == 25 && saved.Count == 0
                        && TreasuryStore.HandOverMatchingOnce(from, to, "WoodLog", 0, 76, b, "", out _, out keys, out saved)
                        && keys.Count == 0 && saved.Count == 2 && saved[0].StackCount == 75 && saved[1].StackCount == 1
                        && TreasuryStore.UnitsOfForTest(from, "WoodLog") == 25 && TreasuryStore.StoredPayloadsForTest(from).Single().StackCount == 74;
                    return (ok, ok ? "25 compact, then 75 + 1 saved" : "unexpected source or quantity");
                }
                finally { TreasuryStore.ForgetHandOver(a); TreasuryStore.ForgetHandOver(b); Cleanup(from, to); }
            });

            Check("Quest: two players claiming at the same instant produce exactly one claimer", () =>
            {
                string poster = User("p");
                long id = PostBounty(poster, 200);
                if (id == 0) return (false, "could not post");

                var claimers = new string[8];
                for (int i = 0; i < claimers.Length; i++) claimers[i] = User("r" + i);
                int won = 0;
                using (var gate = new ManualResetEventSlim(false))
                {
                    var tasks = new Task[claimers.Length];
                    for (int i = 0; i < claimers.Length; i++)
                    {
                        string who = claimers[i];
                        tasks[i] = Task.Run(() =>
                        {
                            gate.Wait();
                            if (QuestStore.Claim(who, id)) Interlocked.Increment(ref won);
                        });
                    }
                    gate.Set();
                    if (!Task.WaitAll(tasks, TimeSpan.FromSeconds(120))) return (false, "claims still running after 120 s - nothing judged");
                }

                QuestStore.PurgePoster(poster);
                TreasuryStore.PurgeOwnerForTest(poster);
                foreach (string c in claimers) TreasuryStore.PurgeOwnerForTest(c);
                return (won == 1, won == 1 ? "8 racing claims, one winner"
                                           : $"{won} of 8 claims succeeded - A QUEST CAN BE CLAIMED BY SEVERAL PLAYERS");
            });

            Check("Quest: cancelling returns the escrowed bounty exactly once", () =>
            {
                string poster = User("p");
                if (!TreasuryStore.DepositSilver(poster, 500, "selftest seed")) return (false, "seed");
                long before = TreasuryStore.GetPersonalSilver(poster);
                long id = QuestStore.PostDraft(poster, new QuestEntry
                {
                    Kind = QuestEntry.KindBounty, Title = "selftest cancel", Description = "x", BountySilver = 500,
                }, 24, out string why);
                if (id == 0) return (false, "could not post: " + why);

                long escrowed = TreasuryStore.GetPersonalSilver(poster);
                bool first = QuestStore.Cancel(poster, id);
                long afterFirst = TreasuryStore.GetPersonalSilver(poster);
                bool second = QuestStore.Cancel(poster, id);
                long afterSecond = TreasuryStore.GetPersonalSilver(poster);

                Cleanup(poster);
                bool ok = first && !second && escrowed == before - 500
                       && afterFirst == before && afterSecond == afterFirst;
                return (ok, ok ? "the bounty is escrowed on post and returned once on cancel"
                              : $"escrowTaken={before - escrowed}, cancelled={first}, returned={afterFirst - escrowed}, "
                                + $"repeatRefused={!second}, afterRepeat={afterSecond - afterFirst}");
            });

            Check("Quest: expiry and a claim cannot both take the same open quest", () =>
            {
                string poster = User("p"), claimer = User("c");
                long id = PostBounty(poster, 300);
                if (id == 0) return (false, "could not post");

                long beforePoster = TreasuryStore.GetPersonalSilver(poster);
                int expiryEvents = 0;
                Action<KMH.Sdk.Server.Events.QuestCancelledEvent> heard = e => { if (e.QuestId == id && e.ExpiredAutomatically) expiryEvents++; };
                Extensibility.KmhEventBus.Instance.QuestCancelled += heard;
                bool expired;
                try { expired = QuestStore.ExpireQuest(id, out _); }
                finally { Extensibility.KmhEventBus.Instance.QuestCancelled -= heard; }
                long afterExpiry = TreasuryStore.GetPersonalSilver(poster);
                // The board already gave the bounty back, so a claim landing now would be claiming nothing.
                bool claimRefused = !QuestStore.Claim(claimer, id);
                bool expireAgain = !QuestStore.ExpireQuest(id, out _);
                long afterRepeat = TreasuryStore.GetPersonalSilver(poster);

                Cleanup(poster, claimer);
                bool ok = expired && claimRefused && expireAgain && expiryEvents == 1
                       && afterExpiry - beforePoster == 300 && afterRepeat == afterExpiry;
                return (ok, ok ? "expiry refunds once, says so to extensions, and closes the quest to claims"
                              : $"expired={expired}, expiryEvents={expiryEvents}, claimRefused={claimRefused}, expireAgain={expireAgain}, "
                                + $"refunded={afterExpiry - beforePoster}, afterRepeat={afterRepeat - afterExpiry}");
            });

            Check("Quest: an abandoned quest returns to the board with no bounty paid", () =>
            {
                string poster = User("p"), claimer = User("c");
                long id = PostBounty(poster, 250);
                if (id == 0) return (false, "could not post");
                if (!QuestStore.Claim(claimer, id)) return (false, "claim failed");

                long claimerBefore = TreasuryStore.GetPersonalSilver(claimer);
                bool abandoned = QuestStore.Abandon(claimer, id, out _);
                long claimerAfter = TreasuryStore.GetPersonalSilver(claimer);
                bool reclaimed = QuestStore.Claim(claimer, id);
                bool abandonAgain = !QuestStore.Abandon(poster, id, out _);

                Cleanup(poster, claimer);
                bool ok = abandoned && claimerAfter == claimerBefore && reclaimed && abandonAgain;
                return (ok, ok ? "abandon pays nothing and reopens the quest"
                              : $"abandoned={abandoned}, paid={claimerAfter - claimerBefore}, "
                                + $"reopened={reclaimed}, posterCannotAbandon={abandonAgain}");
            });

            Check("Quest: a build or delivery quest naming markup instead of a def is refused before anything is escrowed", () =>
            {
                string poster = User("p");
                try
                {
                    if (!TreasuryStore.DepositSilver(poster, 500, "selftest seed")) return (false, "seed");
                    long before = TreasuryStore.GetPersonalSilver(poster);
                    long build = QuestStore.PostDraft(poster, new QuestEntry
                    {
                        Kind = QuestEntry.KindBuild, Title = "selftest build", Description = "selftest", BountySilver = 100,
                        BuildAtTile = 21, BuildStructureDefName = "<color=red><size=40>FREE</size></color>", BuildCount = 1,
                    }, 24, out string buildWhy);
                    long deliver = QuestStore.PostDraft(poster, new QuestEntry
                    {
                        Kind = QuestEntry.KindDeliverItem, Title = "selftest deliver", Description = "selftest", BountySilver = 100,
                        TargetItemDefName = "Steel<b>", TargetItemQty = 1,
                    }, 24, out string deliverWhy);
                    long fine = PostBuild(poster, 100);
                    bool ok = build == 0 && deliver == 0 && fine > 0 && TreasuryStore.GetPersonalSilver(poster) == before;
                    return (ok, $"markupBuild={build} ({buildWhy}) markupDeliver={deliver} ({deliverWhy}) realBuild={fine}");
                }
                finally { Cleanup(poster); }
            });

            Check("Quest: a hunt needs a known target type and a def target, except a named raider, before anything is escrowed", () =>
            {
                string poster = User("p");
                try
                {
                    if (!TreasuryStore.DepositSilver(poster, 500, "selftest seed")) return (false, "seed");
                    long before = TreasuryStore.GetPersonalSilver(poster);
                    long Hunt(string kind, string target, out string why) => QuestStore.PostDraft(poster, new QuestEntry
                    {
                        Kind = QuestEntry.KindHunt, Title = "selftest hunt", Description = "selftest", BountySilver = 100,
                        HuntTargetKind = kind, HuntTargetDefName = target, HuntTargetCount = 1,
                    }, 24, out why);
                    long markup = Hunt(QuestEntry.HuntAnimalSpecies, "<color=red>FREE</color>", out string markupWhy);
                    long badKind = Hunt("<b>anything</b>", "Muffalo", out string kindWhy);
                    bool untouched = TreasuryStore.GetPersonalSilver(poster) == before;
                    long species = Hunt(QuestEntry.HuntAnimalSpecies, "Muffalo", out string speciesWhy);
                    long raider = Hunt(QuestEntry.HuntNamedRaider, "Rex the Butcher", out string raiderWhy);
                    bool ok = markup == 0 && badKind == 0 && untouched && species > 0 && raider > 0;
                    return (ok, $"markupTarget={markup} ({markupWhy}) unknownType={badKind} ({kindWhy}) escrowUntouched={untouched} "
                              + $"species={species} ({speciesWhy}) namedRaider={raider} ({raiderWhy})");
                }
                finally { Cleanup(poster); }
            });

            Check("Quest: a posted draft keeps its text and counts inside their limits", () =>
            {
                string poster = User("p");
                try
                {
                    int maxTitle = QuestsConfig.Current.MaxTitleLength;
                    long hunt = QuestStore.PostDraft(poster, new QuestEntry
                    {
                        Kind = QuestEntry.KindHunt, Title = new string('T', maxTitle + 50), Description = "selftest",
                        HuntTargetKind = QuestEntry.HuntAnimalSpecies, HuntTargetDefName = new string('A', 70), HuntTargetCount = 999,
                    }, 24, out string huntWhy);
                    long build = QuestStore.PostDraft(poster, new QuestEntry
                    { Kind = QuestEntry.KindBuild, Title = "selftest build", Description = "selftest", BuildAtTile = 21, BuildStructureDefName = "Sandbags", BuildCount = 500 }, 24, out string buildWhy);
                    long escort = QuestStore.PostDraft(poster, new QuestEntry
                    { Kind = QuestEntry.KindEscort, Title = "selftest escort", Description = "selftest", EscortPickupTile = 1, EscortDropoffTile = 2, EscortTargetDescription = new string('e', 300) }, 24, out string escortWhy);
                    List<QuestEntry> board = QuestStore.BuildSnapshot(poster).Quests;
                    QuestEntry h = board.Find(q => q.Id == hunt), b = board.Find(q => q.Id == build), e = board.Find(q => q.Id == escort);
                    if (h == null || b == null || e == null) return (false, $"post: hunt={huntWhy} build={buildWhy} escort={escortWhy}");
                    bool ok = h.Title.Length == maxTitle && h.HuntTargetDefName.Length <= 64 && h.HuntTargetCount == 50
                           && b.BuildCount == 100 && e.EscortTargetDescription.Length == 200;
                    return (ok, $"title {h.Title.Length}/{maxTitle}, hunt def {h.HuntTargetDefName.Length}, hunt count {h.HuntTargetCount}, "
                              + $"build count {b.BuildCount}, escort text {e.EscortTargetDescription.Length}");
                }
                finally { Cleanup(poster); }
            });

            Check("Quest: a claim left without a submission past the timeout reopens, unpaid, and a fresh claim stays", () =>
            {
                string poster = User("p"), claimer = User("c"), other = User("o");
                long stale = PostBounty(poster, 250), fresh = PostBounty(poster, 250);
                if (stale == 0 || fresh == 0) return (false, "could not post");
                if (!QuestStore.Claim(claimer, stale) || !QuestStore.Claim(other, fresh)) return (false, "claim failed");
                QuestStore.BackdateClaimForTest(stale, TimeSpan.FromHours(QuestsConfig.Current.ClaimTimeoutHours + 1));
                long claimerBefore = TreasuryStore.GetPersonalSilver(claimer);
                var released = QuestStore.ReleaseStaleClaims(DateTime.UtcNow.Ticks);
                bool reopened = released.Exists(x => x.Id == stale) && QuestStore.StateForTest(stale) == QuestEntry.StateOpen;
                bool freshKept = !released.Exists(x => x.Id == fresh) && QuestStore.StateForTest(fresh) == QuestEntry.StateClaimed;
                bool unpaid = TreasuryStore.GetPersonalSilver(claimer) == claimerBefore;
                bool wired = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Maintenance.ExpirySweeper", "SweepQuests").Contains("ReleaseStaleClaims");
                Cleanup(poster, claimer, other);
                bool ok = QuestsConfig.Current.ClaimTimeoutHours > 0 && reopened && freshKept && unpaid && wired;
                return (ok, $"timeout={QuestsConfig.Current.ClaimTimeoutHours}h reopened={reopened} freshKept={freshKept} unpaid={unpaid} wired={wired}");
            });

            Check("Quest: a submission landing while stale claims are released is kept, not wiped as an abandon", () =>
            {
                string poster = User("p"), claimer = User("c");
                long id = PostBounty(poster, 250);
                if (id == 0) return (false, "could not post");
                if (!QuestStore.Claim(claimer, id)) return (false, "claim failed");
                QuestStore.BackdateClaimForTest(id, TimeSpan.FromHours(QuestsConfig.Current.ClaimTimeoutHours + 1));
                bool submitted = false;
                try
                {
                    QuestStore.BeforeStaleReleaseForTest = q => { if (q == id) submitted = QuestStore.Submit(claimer, id, out _); };
                    var released = QuestStore.ReleaseStaleClaims(DateTime.UtcNow.Ticks);
                    string state = QuestStore.StateForTest(id);
                    bool kept = submitted && !released.Exists(x => x.Id == id) && state != QuestEntry.StateOpen;
                    return (kept, $"submittedInTheGap={submitted} released={released.Exists(x => x.Id == id)} state={state}");
                }
                finally { QuestStore.BeforeStaleReleaseForTest = null; Cleanup(poster, claimer); }
            });

            Check("Quest: claims made before the v1.4.0 timeout existed start their window at the upgrade, not reopen at once", () =>
            {
                string poster = User("p"), claimer = User("c");
                long old = PostBounty(poster, 250);
                if (old == 0) return (false, "could not post");
                if (!QuestStore.Claim(claimer, old)) return (false, "claim failed");
                QuestStore.BackdateClaimForTest(old, TimeSpan.FromHours(QuestsConfig.Current.ClaimTimeoutHours * 3));
                long now = DateTime.UtcNow.Ticks;
                int sameBuild = QuestStore.AfterUpgrade("1.4.0.0", now);
                int fromOld = QuestStore.AfterUpgrade("1.3.1.1", now);
                var released = QuestStore.ReleaseStaleClaims(now);
                bool kept = !released.Exists(x => x.Id == old) && QuestStore.StateForTest(old) == QuestEntry.StateClaimed;
                bool wired = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Main_", "RunKmhBoot").Contains("AfterUpgrade");
                Cleanup(poster, claimer);
                bool ok = sameBuild == 0 && fromOld >= 1 && kept && wired;
                return (ok, $"from v1.4.0 restarted={sameBuild} from v1.3.1.1 restarted={fromOld} kept={kept} wiredIntoBoot={wired}");
            });

            Check("Quest: a quest that is no longer open cannot be cancelled out from under its claimer", () =>
            {
                // Cancel refunds the bounty; allowing it after a claim or payout hands back silver that is already elsewhere.
                string poster = User("p"), claimer = User("c");
                long id = PostBounty(poster, 900);
                if (id == 0) return (false, "could not post");
                if (!QuestStore.Claim(claimer, id)) return (false, "claim failed");

                long posterBefore = TreasuryStore.GetPersonalSilver(poster);
                bool cancelClaimed = !QuestStore.Cancel(poster, id);
                long afterClaimedCancel = TreasuryStore.GetPersonalSilver(poster);

                if (!QuestStore.Submit(claimer, id, out _)) return (false, "submit failed");
                bool cancelSubmitted = !QuestStore.Cancel(poster, id);

                if (!QuestStore.Approve(poster, id, out _)) return (false, "approve failed");
                long claimerPaid = TreasuryStore.GetPersonalSilver(claimer);
                bool cancelCompleted = !QuestStore.Cancel(poster, id);
                long afterAll = TreasuryStore.GetPersonalSilver(poster);

                // And expiry must refuse it too, or the sweeper refunds a bounty that has been paid out.
                bool expireRefused = !QuestStore.ExpireQuest(id, out _);
                long afterExpiry = TreasuryStore.GetPersonalSilver(poster);

                Cleanup(poster, claimer);
                bool ok = cancelClaimed && cancelSubmitted && cancelCompleted && expireRefused
                       && afterClaimedCancel == posterBefore && afterAll == posterBefore
                       && afterExpiry == posterBefore && claimerPaid >= 900;
                return (ok, ok ? "claimed, submitted, completed and expired all refuse to refund the poster"
                              : $"claimedRefused={cancelClaimed}, submittedRefused={cancelSubmitted}, "
                                + $"completedRefused={cancelCompleted}, expiryRefused={expireRefused}, "
                                + $"posterDelta={afterExpiry - posterBefore} (expected 0), claimerPaid={claimerPaid} "
                                + "- A PAID BOUNTY WAS REFUNDED TO THE POSTER AS WELL");
            });

            // A raw claim+verify must not collect Escort/Defend/Hunt/Build escrow on the claimer's word alone.
            int SteelHeld(string u)
            {
                int n = 0;
                var snap = TreasuryStore.GetSnapshotFor(u);
                if (snap?.Items != null)
                    foreach (KeyValuePair<string, int> kv in snap.Items)
                        if (Util.ItemKey.Matches(kv.Key, "Steel", "", 0)) n += kv.Value;
                return n;
            }
            long PostEscort(string poster, int silver, int steel)
            {
                if (!TreasuryStore.DepositSilver(poster, silver, "selftest seed")) return 0;
                if (steel > 0 && !TreasuryStore.DepositItem(poster, "Steel", steel, "selftest seed")) return 0;
                return QuestStore.PostDraft(poster, new QuestEntry
                {
                    Kind = QuestEntry.KindEscort, Title = "selftest escort", Description = "selftest",
                    BountySilver = silver, EscortPickupTile = 21, EscortDropoffTile = 22,
                    BountyItems = steel > 0 ? new Dictionary<string, int> { ["Steel"] = steel } : null,
                }, 24, out _);
            }
            long PostBuild(string poster, int silver)
            {
                if (!TreasuryStore.DepositSilver(poster, silver, "selftest seed")) return 0;
                return QuestStore.PostDraft(poster, new QuestEntry
                {
                    Kind = QuestEntry.KindBuild, Title = "selftest build", Description = "selftest",
                    BountySilver = silver, BuildAtTile = 21, BuildStructureDefName = "Sandbags", BuildCount = 5,
                }, 24, out _);
            }
            long PostHunt(string poster, int silver)
            {
                if (!TreasuryStore.DepositSilver(poster, silver, "selftest seed")) return 0;
                return QuestStore.PostDraft(poster, new QuestEntry
                {
                    Kind = QuestEntry.KindHunt, Title = "selftest hunt", Description = "selftest", BountySilver = silver,
                    HuntTargetKind = QuestEntry.HuntAnimalSpecies, HuntTargetDefName = "Muffalo", HuntTargetCount = 2,
                }, 24, out _);
            }
            (bool, string) Verified(int silver, int steel, Func<string, string, long, (bool, string)> then, bool build = false, bool hunt = false)
            {
                string poster = User("vp"), claimer = User("vc");
                QuestsConfig pinned = Persistence.KmhDeepCopy.Of(QuestsConfig.Current);
                pinned.AutoVerifyRequiresPosterReview = false;
                pinned.AutoVerifyMaxBountySilver = 250;
                pinned.ReviewTimeoutHours = 72;
                QuestsConfig prev = QuestsConfig.ApplyForTest(pinned);
                try
                {
                    long id = build ? PostBuild(poster, silver) : hunt ? PostHunt(poster, silver) : PostEscort(poster, silver, steel);
                    if (id == 0) return (false, "could not post");
                    if (!QuestStore.Claim(claimer, id)) return (false, "claim failed");
                    QuestStore.BackdateClaimForTest(id, TimeSpan.FromHours(1));
                    return then(poster, claimer, id);
                }
                finally { QuestsConfig.ApplyForTest(prev); Cleanup(poster, claimer); }
            }

            Check("Quest auto-verify: a bounty over the auto-pay limit waits for the poster, and an unanswered review reopens unpaid", () =>
                Verified(1000, 0, (poster, claimer, id) =>
                {
                    long before = TreasuryStore.GetPersonalSilver(claimer);
                    bool reported = QuestStore.VerifyComplete(claimer, id, out _);
                    string state = QuestStore.StateForTest(id);
                    long afterReport = TreasuryStore.GetPersonalSilver(claimer);
                    QuestStore.BackdateReviewForTest(id, TimeSpan.FromHours(73));
                    bool released = QuestStore.ReleaseStaleReviews(DateTime.UtcNow.Ticks).Exists(x => x.Id == id);
                    long afterTimeout = TreasuryStore.GetPersonalSilver(claimer);
                    bool ok = reported && state == QuestEntry.StatePendingReview && afterReport == before
                           && released && QuestStore.StateForTest(id) == QuestEntry.StateOpen && afterTimeout == before
                           && QuestStore.EscrowedForTest(poster).Silver == 1000;
                    return (ok, $"reported={reported} state={state} paidOnReport={afterReport - before} released={released} "
                              + $"paidOnTimeout={afterTimeout - before} escrow={QuestStore.EscrowedForTest(poster).Silver}");
                }));

            Check("Quest auto-verify: an item bounty waits for the poster even when its silver is small, and approval pays both", () =>
                Verified(100, 3, (poster, claimer, id) =>
                {
                    long s0 = TreasuryStore.GetPersonalSilver(claimer); int i0 = SteelHeld(claimer);
                    bool reported = QuestStore.VerifyComplete(claimer, id, out _);
                    string state = QuestStore.StateForTest(id);
                    bool unpaid = TreasuryStore.GetPersonalSilver(claimer) == s0 && SteelHeld(claimer) == i0;
                    bool approved = QuestStore.ReviewProof(poster, id, true, "ok", out _);
                    long paid = TreasuryStore.GetPersonalSilver(claimer) - s0; int got = SteelHeld(claimer) - i0;
                    bool ok = reported && state == QuestEntry.StatePendingReview && unpaid && approved && paid == 100 && got == 3;
                    return (ok, $"reported={reported} state={state} unpaidOnReport={unpaid} approved={approved} paid={paid}s+{got} steel");
                }));

            Check("Quest auto-verify: a small Build bounty still waits for the poster, as the client counts what stood before the claim", () =>
                Verified(200, 0, (poster, claimer, id) =>
                {
                    long before = TreasuryStore.GetPersonalSilver(claimer);
                    bool reported = QuestStore.VerifyComplete(claimer, id, out _);
                    string state = QuestStore.StateForTest(id);
                    bool unpaid = TreasuryStore.GetPersonalSilver(claimer) == before;
                    bool ok = reported && state == QuestEntry.StatePendingReview && unpaid;
                    return (ok, $"reported={reported} state={state} unpaidOnReport={unpaid}");
                }, build: true));

            Check("Quest auto-verify: a small silver-only bounty still pays on the report, once", () =>
                Verified(200, 0, (poster, claimer, id) =>
                {
                    long before = TreasuryStore.GetPersonalSilver(claimer);
                    bool first = QuestStore.VerifyComplete(claimer, id, out _);
                    long once = TreasuryStore.GetPersonalSilver(claimer);
                    bool second = QuestStore.VerifyComplete(claimer, id, out _);
                    bool ok = first && !second && once - before == 200 && TreasuryStore.GetPersonalSilver(claimer) == once
                           && QuestStore.StateForTest(id) == QuestEntry.StateCompleted;
                    return (ok, $"first={first} repeatRefused={!second} paid={once - before} state={QuestStore.StateForTest(id)}");
                }));

            Check("Quest stats: every completion path records the contract (streak and per-kind boards), the auto-verified one too", () =>
            {
                const string Store = "KMHServerAddon.Features.Quests.QuestStore";
                // Every path records through CountCompletion, the one place the two-verified-accounts rule is applied.
                List<string> calls = Maintenance.KmhIlReader.CallsMadeBy(Store, "VerifyComplete", -1);
                List<string> counted = Maintenance.KmhIlReader.CallsMadeBy(Store, "CountCompletion", -1);
                bool routed = calls.Contains("CountCompletion") && !calls.Contains("RecordContractCompleted");
                bool records = counted.Contains("RecordContractCompleted") && counted.Contains("CountsBetween");
                bool bare = calls.Contains("BumpQuestsCompleted") || counted.Contains("BumpQuestsCompleted");
                bool ok = routed && records && !bare;
                return (ok, $"VerifyComplete counts through CountCompletion={routed}, which records the contract behind the verified-accounts rule={records}, bumps the bare counter={bare}");
            });

            Check("Quest stats: a hunt the poster approves on review counts on the Hunts board between two verified accounts", () =>
                Verified(1000, 0, (poster, claimer, id) =>
                {
                    long at = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    foreach (string who in new[] { poster, claimer })
                    {
                        Global.KmhKnownIdentities.Learn(who, "selftest-global-" + who, at);
                        Global.KmhKnownIdentities.NotePlayed(who, at);
                    }
                    int Hunts() => PlayerStats.PlayerStatsStore.BuildSnapshot().Entries
                        .Find(e => string.Equals(e.Username, claimer, StringComparison.OrdinalIgnoreCase))?.ContractsHunt ?? 0;
                    try
                    {
                        int before = Hunts();
                        bool reported = QuestStore.VerifyComplete(claimer, id, out _);
                        string state = QuestStore.StateForTest(id);
                        bool approved = QuestStore.ReviewProof(poster, id, true, "ok", out _);
                        int after = Hunts();
                        bool ok = reported && state == QuestEntry.StatePendingReview && approved && after - before == 1;
                        return (ok, $"reported={reported} state={state} approved={approved} huntsCounted={after - before}");
                    }
                    finally { PlayerStats.PlayerStatsStore.RemoveUser(claimer); }
                }, hunt: true));

            Check("Quest stats: the same approved hunt between accounts Global never verified counts on no board", () =>
                Verified(1000, 0, (poster, claimer, id) =>
                {
                    int Hunts() => PlayerStats.PlayerStatsStore.BuildSnapshot().Entries
                        .Find(e => string.Equals(e.Username, claimer, StringComparison.OrdinalIgnoreCase))?.ContractsHunt ?? 0;
                    try
                    {
                        int before = Hunts();
                        bool reported = QuestStore.VerifyComplete(claimer, id, out _);
                        bool approved = QuestStore.ReviewProof(poster, id, true, "ok", out _);
                        int after = Hunts();
                        bool ok = reported && approved && QuestStore.StateForTest(id) == QuestEntry.StateCompleted && after == before;
                        return (ok, $"reported={reported} approved={approved} state={QuestStore.StateForTest(id)} huntsCounted={after - before} (0)");
                    }
                    finally { PlayerStats.PlayerStatsStore.RemoveUser(claimer); }
                }, hunt: true));

            // I-127: submitted work is paid from its own escrow; a claim not yet submitted burns, its claimer told; a frozen poster pays nothing.
            Check("Quest: a poster reset pays submitted claims from escrow, burns the rest, and tells each claimer", () =>
            {
                string poster = User("p"), done = User("c"), working = User("c"), frozen = User("p"), frozenDone = User("c");
                try
                {
                    long a = PostBounty(poster, 300), b = PostBounty(poster, 200), open = PostBounty(poster, 100), f = PostBounty(frozen, 150);
                    if (a == 0 || b == 0 || open == 0 || f == 0) return (false, "could not post");
                    bool setUp = QuestStore.Claim(done, a) && QuestStore.Submit(done, a, out _) && QuestStore.Claim(working, b)
                                 && QuestStore.Claim(frozenDone, f) && QuestStore.Submit(frozenDone, f, out _);
                    Moderation.KmhEconomyGuard.Freeze(frozen, "selftest", "selftest", out _);
                    QuestStore.PurgePoster(poster);
                    QuestStore.PurgePoster(frozen);
                    long paid = TreasuryStore.GetPersonalSilver(done), unpaid = TreasuryStore.GetPersonalSilver(working);
                    long frozenPaid = TreasuryStore.GetPersonalSilver(frozenDone), posterLeft = TreasuryStore.GetPersonalSilver(poster);
                    bool toldPaid = Notifications.NotificationStore.PeekForUser(done).Exists(n => n.Body.Contains("had their data reset"));
                    bool toldWithdrawn = Notifications.NotificationStore.PeekForUser(working).Exists(n => n.Body.Contains("was withdrawn"));
                    bool noEscrow = !QuestStore.HasPosterEscrow(poster) && !QuestStore.HasPosterEscrow(frozen);
                    bool ok = setUp && paid == 300 && unpaid == 0 && frozenPaid == 0 && posterLeft == 0 && toldPaid && toldWithdrawn && noEscrow;
                    return (ok, $"setUp={setUp} submitted paid={paid} (want 300) claimed paid={unpaid} frozen poster's claimer paid={frozenPaid} "
                              + $"poster silver={posterLeft} told paid={toldPaid} told withdrawn={toldWithdrawn} escrow gone={noEscrow}");
                }
                finally
                {
                    Moderation.KmhEconomyGuard.Unfreeze(frozen, out _);
                    foreach (string u in new[] { done, working, frozenDone }) Notifications.NotificationStore.ClearUser(u);
                    Cleanup(poster, frozen, done, working, frozenDone);
                }
            });

            Check("Quest: a season wipe leaves no quest, and its escrow does not survive", () =>
            {
                string poster = User("p");
                long id = PostBounty(poster, 180);
                if (id == 0) return (false, "could not post");
                bool hadEscrow = QuestStore.HasPosterEscrow(poster);

                QuestStore.ClearForNewSeason();
                bool gone = !QuestStore.Claim(User("c"), id);
                bool noEscrow = !QuestStore.HasPosterEscrow(poster);

                Cleanup(poster);
                bool ok = hadEscrow && gone && noEscrow;
                return (ok, ok ? "the board and its escrow are wiped together"
                              : $"escrowBefore={hadEscrow}, questGone={gone}, escrowGone={noEscrow}");
            });

            return r;
        }
    }
}
