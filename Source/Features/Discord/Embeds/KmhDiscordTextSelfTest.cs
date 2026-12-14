using System.Collections.Generic;
using System.Linq;

namespace KMHServerAddon.Features.Discord
{
    // The relay flattens sender and body into one line, so a surviving newline forges somebody else's message.
    internal static class KmhDiscordTextSelfTest
    {
        private const string Zwsp = "​";

        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();

            // Reading the quantity from the listing's segment would make "Buy 1" on #57 buy 57.
            {
                var listing = new Marketplace.Dto.MarketplaceListing { Id = 57, RemainingQty = 80, SellerUsername = "seller" };
                var got = new List<string>();
                foreach (Kmh.Discord.Wire.KmhButtonSpec b in DiscordBuyButton.BuildBuyComponents(listing).Buttons)
                {
                    bool parsed = DiscordBuyButton.TryParse(b.CustomId, out _, out long id, out string qty);
                    got.Add($"{b.Label}->{(parsed ? id + "x" + DiscordBuyButton.QuantityFor(qty, listing.RemainingQty) : "unparsed")}");
                }
                string joined = string.Join(", ", got);
                r.Add(("Discord: a buy button buys the quantity on its label, from the listing it names",
                       joined == "Buy 1->57x1, Buy 10->57x10, Buy all (80)->57x80", joined));
            }

            // One set of refusals and one purchase for the command and the button, so they cannot drift apart.
            {
                var listing = new Marketplace.Dto.MarketplaceListing { Id = 9, RemainingQty = 5, SellerUsername = "Seller", UnitPriceSilver = 1_000_000_000 };
                string missing = DiscordTradeCommands.WhyNotBuy("buyer", 9, null, 1);
                string own = DiscordTradeCommands.WhyNotBuy("seller", 9, listing, 1);
                string huge = DiscordTradeCommands.WhyNotBuy("buyer", 9, listing, 3);
                string fine = DiscordTradeCommands.WhyNotBuy("buyer", 9, listing, 2);
                string ns = "KMHServerAddon.Features.Discord.";
                bool shared = new[] { ("DiscordTradeCommands", "HandleBuy"), ("DiscordBuyButton", "HandleBuyClick") }
                    .All(p => { var c = Maintenance.KmhIlReader.CallsMadeBy(ns + p.Item1, p.Item2); return c.Contains("WhyNotBuy") && c.Contains("Purchase"); });
                // The one path is a counted value op, so a reset or backup waits for a Discord purchase.
                bool counted = Maintenance.KmhIlReader.CallsMadeBy(ns + "DiscordTradeCommands", "Purchase").Contains("BeginFeature");
                bool ok = (missing ?? "").Contains("not found") && (own ?? "").Contains("own") && (huge ?? "").Contains("too large")
                       && fine == null && shared && counted;
                r.Add(("Discord: !kmh-buy and the buy button refuse the same way and buy through one path", ok,
                       $"missing={missing} own={own} huge={huge} fine={fine ?? "ok"} shared={shared} counted={counted}"));
            }

            {
                var created = new HashSet<ulong> { 20 };
                var handMade = new[] { (10UL, "Staff (Admin)") };
                var both = new[] { (10UL, "Staff (Admin)"), (20UL, "Staff (Admin)") };
                DiscordGuildRoleSync.RoleChoice refused = DiscordGuildRoleSync.Choose(handMade, "Staff (Admin)", created, out _);
                DiscordGuildRoleSync.RoleChoice ours = DiscordGuildRoleSync.Choose(both, "Staff (Admin)", created, out ulong id);
                DiscordGuildRoleSync.RoleChoice fresh = DiscordGuildRoleSync.Choose(handMade, "Farmers (Member)", created, out _);
                r.Add(("Discord: a guild named after an owner's role is not given that role",
                       refused == DiscordGuildRoleSync.RoleChoice.Refuse && ours == DiscordGuildRoleSync.RoleChoice.UseOurs && id == 20
                       && fresh == DiscordGuildRoleSync.RoleChoice.Create, $"{refused}/{ours}:{id}/{fresh}"));
                r.Add(("Discord: role sync takes away only roles it made",
                       !DiscordGuildRoleSync.MayRemove(10, "Staff (Admin)", "", created)
                       && DiscordGuildRoleSync.MayRemove(20, "Staff (Admin)", "", created)
                       && !DiscordGuildRoleSync.MayRemove(20, "Staff (Admin)", "Staff (Admin)", created), ""));

                var made = new HashSet<ulong> { 20, 21, 22, 23 };
                var madeFor = new Dictionary<ulong, (string Guild, string Incarnation)>
                    { [20] = ("Raiders", "inc-old"), [21] = ("Farmers", "inc-live"), [22] = ("Legacy", "") };
                HashSet<ulong> retired = DiscordGuildRoleSync.Retired(madeFor, g => g == "Farmers" ? "inc-live" : g == "Raiders" ? "inc-new" : null);
                bool ownerGoes = DiscordGuildRoleSync.MayRemove(23, "Raiders (Owner)", "Raiders (Admin)", made);
                bool oldGoes = DiscordGuildRoleSync.MayRemove(20, "Raiders (Member)", "Raiders (Member)", made, retired);
                bool notReused = DiscordGuildRoleSync.Choose(new[] { (20UL, "Raiders (Member)") }, "Raiders (Member)", made, out _, retired)
                                 == DiscordGuildRoleSync.RoleChoice.Create;
                bool retiredOnly = retired.Contains(20) && !retired.Contains(21) && !retired.Contains(22);
                bool quiet = !DiscordGuildRoleSync.ChangesRoles("treasury") && DiscordGuildRoleSync.ChangesRoles("member_left")
                          && DiscordGuildRoleSync.ChangesRoles("rank_changed") && DiscordGuildRoleSync.ChangesRoles("created");
                string guildless = "selftest_roles_" + System.Guid.NewGuid().ToString("N").Substring(0, 8);
                DiscordGuildRoleSync.SetApplied(guildless, "", 5, true, save: false);
                bool remembered = DiscordGuildRoleSync.AppliedForTest(guildless, out string kept) && kept == "";
                r.Add(("Discord: an owner's role is taken back, a re-created guild never inherits the old roles, and vault activity reconciles nothing",
                       ownerGoes && oldGoes && notReused && retiredOnly && quiet && remembered,
                       $"ownerRemoved={ownerGoes} retiredRemoved={oldGoes} retiredNotReused={notReused} retiredSet={retiredOnly} treasuryIgnored={quiet} emptyRemembered={remembered}"));

                // ES-D8: a relink strips the account that held the roles before the new one is served.
                bool relink = DiscordGuildRoleSync.PreviousAccount(5, 9, true) == 5 && DiscordGuildRoleSync.PreviousAccount(9, 9, true) == 0
                           && DiscordGuildRoleSync.PreviousAccount(0, 9, true) == 0 && DiscordGuildRoleSync.PreviousAccount(5, 9, false) == 0;
                bool wiredRelink = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordGuildRoleSync", "ReconcileUser").Contains("PreviousAccount")
                                && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordGuildRoleSync", "ReconcileAll").Contains("DeleteRetiredRoles");
                r.Add(("Discord: a relinked player's roles leave the old account; a retired guild role is deleted after a full pass",
                       relink && wiredRelink, $"rule={relink} wired={wiredRelink}"));
            }

            {
                string coded = DiscordText.InCode("Steel`\n```**@everyone** [x](https://evil.example)");
                const string Browse = "KMHServerAddon.Features.Discord.DiscordBrowseCommands";
                bool wired = Maintenance.KmhIlReader.CallsMadeBy(Browse, "HandleTreasury").Contains("InCode")
                          && Maintenance.KmhIlReader.CallsMadeBy(Browse, "HandleHistory").Contains("InCode")
                          && Maintenance.KmhIlReader.CallsMadeBy(Browse, "HandleCatalog").Contains("InCode")
                          && Maintenance.KmhIlReader.CallsMadeBy(Browse, "HandleCompare").Contains("Escape")
                          && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordSlashCommands", "DoPlayers").Contains("SafeName");
                bool ok = coded.IndexOf('`') < 0 && coded.IndexOf('\n') < 0 && wired;
                r.Add(("Discord: item labels, notes and names cannot close a code span or format a command reply", ok, $"coded='{coded}' wired={wired}"));
            }

            {
                var stranger = new ServerClient(null, null, createListener: false);
                bool notLive = !DiscordPlayerAnnouncer.Admitted(stranger, "selftest_join");
                List<string> login = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.Patches.Patch_InformationDisplayer_Connect", "Postfix");
                List<string> gate = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordPlayerAnnouncer", "Admitted");
                bool waits = login.Contains("AnnounceWhenAdmitted") && !login.Contains("AnnounceJoined")
                          && gate.Contains("IsBannedAccount") && gate.Contains("IsHeld");
                // Not driven for real: a live server's `kmh selftest` would post the fake join and leave to Discord.
                bool pruneLeaves = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordPlayerAnnouncer", "AnnounceJoined").Contains("Departed");
                r.Add(("Discord: a player whose client vanished without a disconnect still leaves, once, with the SDK's leave event",
                       pruneLeaves && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordPlayerAnnouncer", "Departed").Contains("RaisePlayerLeft"), ""));
                r.Add(("Discord: a join is announced only once the session is admitted, never for a refused or held one", notLive && waits,
                       $"strangerAdmitted={!notLive} waitsForAdmission={waits}"));
            }

            {
                // The dispatcher's parts have the bot mention and prefix stripped already; the raw content still has both.
                string quoted = DiscordCommandUtil.ItemWords(new[] { "kmh-sell", "\"packaged", "survival", "meal\"", "20", "15" }, 1, 4);
                string plain = DiscordCommandUtil.ItemWords(new[] { "kmh-wtb", "add", "power_armor", "1", "800" }, 2, 3);
                List<string> sell = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordTradeCommands", "HandleSell");
                bool wired = sell.Contains("ItemWords") && !sell.Contains("get_Content");
                r.Add(("Discord: a sell or want-to-buy names its item from the parsed command, quoted or not",
                       quoted == "packaged survival meal" && plain == "power armor" && wired, $"'{quoted}' '{plain}' wired={wired}"));

                int Autocompleted(IEnumerable<global::Discord.ApplicationCommandOptionProperties> options)
                    => options == null ? 0 : options.Sum(o => (o.IsAutocomplete == true ? 1 : 0) + Autocompleted(o.Options));
                int direct = Autocompleted(Kmh.Discord.Wire.KmhSlashTree.Build(coordinator: false).Options.GetValueOrDefault());
                int routed = Autocompleted(Kmh.Discord.Wire.KmhSlashTree.Build().Options.GetValueOrDefault());
                r.Add(("Discord: direct mode's slash tree asks nothing it cannot autocomplete; the coordinator's still names a server",
                       direct == 0 && routed > 0, $"direct={direct} coordinator={routed}"));

                // A backtick would close the reply's code span and let the rest render as a masked link from the bot.
                string echoed = DiscordCommandUtil.AmbiguousItems("x` [Free prize](https://evil.example) `", new List<string>());
                r.Add(("Discord: a typed item query echoed back cannot leave its code span",
                       echoed.Count(ch => ch == '`') == 2, echoed.Replace("\n", " / ")));
            }

            {
                string frozen = "selftest_showcase_" + System.Guid.NewGuid().ToString("N").Substring(0, 8);
                bool keepsClean = DiscordShowcaseSweep.SweepKeeps(frozen);
                Moderation.KmhEconomyGuard.Freeze(frozen, "selftest", "selftest", out _);
                bool skipsFrozen = !DiscordShowcaseSweep.SweepKeeps(frozen);
                Moderation.KmhEconomyGuard.ResetForTest();
                bool first = DiscordShowcaseSweep.Unchanged(frozen, 7, "text"), same = DiscordShowcaseSweep.Unchanged(frozen, 7, "text");
                bool edited = DiscordShowcaseSweep.Unchanged(frozen, 7, "new text");
                List<string> sweep = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordShowcaseSweep", "RefreshShowcasesAsync");
                bool wired = sweep.Contains("SweepKeeps") && sweep.Contains("Unchanged");
                bool ok = keepsClean && skipsFrozen && !first && same && !edited && wired;
                r.Add(("Discord: the showcase sweep leaves a frozen or banned player's showcase alone and skips unchanged ones", ok,
                       $"clean={keepsClean} frozenSkipped={skipsFrozen} firstLook={!first} repeatSkipped={same} changeEdits={!edited} wired={wired}"));
            }

            {
                long now = System.DateTime.UtcNow.Ticks;
                ulong asker = 900_000_000_000UL + (ulong)new System.Random().Next(1, 1_000_000);
                int granted = 0;
                for (int i = 0; i <= DiscordLeaderboardPoster.ImagesPerUserPerMinute; i++) if (DiscordLeaderboardPoster.MaySendImage(asker, now)) granted++;
                bool otherStillGets = DiscordLeaderboardPoster.MaySendImage(asker + 1, now);
                var board = new Leaderboards.LeaderboardBoardDto { Key = "selftest-" + asker, Title = "Selftest", Season = 1 };
                int before = DiscordLeaderboardPoster.RendersForTest;
                string threw = "";
                try { DiscordLeaderboardPoster.Image(board, new DiscordConfig()); DiscordLeaderboardPoster.Image(board, new DiscordConfig()); }
                catch (System.Exception ex) { threw = ex.GetType().Name; }
                int renders = DiscordLeaderboardPoster.RendersForTest - before;
                bool wired = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordSlashCommands", "DoLeaderboard").Contains("MaySendImage");
                bool ok = granted == DiscordLeaderboardPoster.ImagesPerUserPerMinute && otherStillGets && renders == 1 && wired;
                r.Add(("Discord: a leaderboard picture is rendered once a minute per board and rationed per Discord user", ok,
                       $"imagesGranted={granted}/{DiscordLeaderboardPoster.ImagesPerUserPerMinute + 1} otherUser={otherStillGets} renders={renders}{(threw.Length > 0 ? " threw " + threw : "")} wired={wired}"));

                var burstBoard = new Leaderboards.LeaderboardBoardDto { Key = "selftest-burst-" + asker, Title = "Selftest", Season = 1 };
                int beforeBurst = DiscordLeaderboardPoster.RendersForTest;
                var go = new System.Threading.Barrier(2);
                System.Threading.Tasks.Task Ask() => System.Threading.Tasks.Task.Run(() => { go.SignalAndWait(5000); DiscordLeaderboardPoster.Image(burstBoard, new DiscordConfig()); });
                bool drawn = System.Threading.Tasks.Task.WaitAll(new[] { Ask(), Ask() }, 60000);
                int burst = DiscordLeaderboardPoster.RendersForTest - beforeBurst;
                const string Bridge = "KMHServerAddon.Features.Discord.DiscordBridge";
                bool prefixRationed = Maintenance.KmhIlReader.CallsMadeBy(Bridge, "HandleLeaderboard").Contains("MaySendImage");
                r.Add(("Discord: two asks for one board at once draw it once, and the prefix command is rationed like the slash one",
                       drawn && burst == 1 && prefixRationed, $"finished={drawn} renders={burst} prefixRationed={prefixRationed}"));
            }

            {
                // Off the gateway task, which a store read or a picture would otherwise stall, yet still one at a time and in order.
                var order = new List<int>();
                int running = 0, overlapped = 0;
                for (int i = 0; i < 3; i++)
                {
                    int n = i;
                    DiscordBridge.QueueForTest(async () =>
                    {
                        if (System.Threading.Interlocked.Increment(ref running) > 1) System.Threading.Interlocked.Increment(ref overlapped);
                        await System.Threading.Tasks.Task.Delay(20).ConfigureAwait(false);
                        lock (order) order.Add(n);
                        System.Threading.Interlocked.Decrement(ref running);
                    });
                }
                var hold = new System.Threading.ManualResetEventSlim(false);
                int accepted = DiscordBridge.QueueForTest(() => System.Threading.Tasks.Task.Run(() => hold.Wait(10000))) ? 1 : 0;
                int ran = 0;
                for (int i = 0; i < DiscordBridge.MaxWaitingCommands + 8; i++)
                    if (DiscordBridge.QueueForTest(() => { System.Threading.Interlocked.Increment(ref ran); return System.Threading.Tasks.Task.CompletedTask; })) accepted++;
                int waitingAtPeak = DiscordBridge.WaitingForTest;
                hold.Set();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (DiscordBridge.WaitingForTest > 0 && clock.ElapsedMilliseconds < 15000) System.Threading.Thread.Sleep(10);
                bool drained = DiscordBridge.WaitingForTest == 0;
                string got;
                lock (order) got = string.Join(",", order);
                List<string> onMessage = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordBridge", "HandleMessageAsync");
                bool offGateway = onMessage.Contains("QueueCommand") && !onMessage.Contains("HandleLeaderboard") && !onMessage.Contains("HandleRank");
                bool capped = waitingAtPeak <= DiscordBridge.MaxWaitingCommands && accepted < DiscordBridge.MaxWaitingCommands + 9 && ran == accepted - 1;
                bool ok = got == "0,1,2" && overlapped == 0 && drained && capped && offGateway;
                r.Add(("Discord: prefix commands run off the gateway, one at a time and in order, and a flood past the queue is dropped", ok,
                       $"order={got} overlapped={overlapped} drained={drained} accepted={accepted}/{DiscordBridge.MaxWaitingCommands + 9} ran={ran} peak={waitingAtPeak} offGateway={offGateway}"));
            }

            {
                long nowUnix = System.DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                bool late = DiscordCoordinatorLink.Expired(new Kmh.Discord.Wire.KmhDiscordCommandRequest { ExpiresAtUnix = nowUnix - 1 }, nowUnix);
                bool fresh = !DiscordCoordinatorLink.Expired(new Kmh.Discord.Wire.KmhDiscordCommandRequest { ExpiresAtUnix = nowUnix + 10 }, nowUnix)
                          && !DiscordCoordinatorLink.Expired(new Kmh.Discord.Wire.KmhDiscordCommandRequest(), nowUnix);
                long dropsBefore = DiscordCoordinatorLink.DroppedForTest;
                DiscordCoordinatorLink.ClearOutboxForTest();
                for (int i = 0; i < 520; i++) DiscordCoordinatorLink.Enqueue(new Kmh.Discord.Wire.KmhDiscordOutbound());
                long dropped = DiscordCoordinatorLink.DroppedForTest - dropsBefore;
                DiscordCoordinatorLink.ClearOutboxForTest();
                const string Link = "KMHServerAddon.Features.Discord.DiscordCoordinatorLink";
                bool ownLoop = Maintenance.KmhIlReader.CallsMadeBy(Link, "Start").Contains("SendLoopAsync")
                            && !Maintenance.KmhIlReader.CallsMadeBy(Link, "RunAsync").Contains("FlushAsync")
                            && Maintenance.KmhIlReader.CallsMadeBy(Link, "OnCommand").Contains("Expired");
                bool ok = late && fresh && dropped == 8 && ownLoop;
                r.Add(("Discord: coordinator posts go out on their own loop, drops are counted, and a command past its window never runs", ok,
                       $"lateRefused={late} freshRuns={fresh} dropped={dropped} (8 expected) ownSendLoop={ownLoop}"));

                // ES-D1: HttpClient's timeout is a TaskCanceledException; only our own stop may end a loop.
                using (var stopped = new System.Threading.CancellationTokenSource())
                {
                    stopped.Cancel();
                    bool rule = !DiscordCoordinatorLink.IsShutdown(new System.Threading.Tasks.TaskCanceledException("timeout"), System.Threading.CancellationToken.None)
                             && DiscordCoordinatorLink.IsShutdown(new System.OperationCanceledException(), stopped.Token)
                             && !DiscordCoordinatorLink.IsShutdown(new System.InvalidOperationException(), stopped.Token);
                    bool loops = Maintenance.KmhIlReader.CallsMadeBy(Link, "RunAsync").Contains("IsShutdown")
                              && Maintenance.KmhIlReader.CallsMadeBy(Link, "SendLoopAsync").Contains("IsShutdown");
                    r.Add(("Discord: a timed-out coordinator call backs off and retries; only the server's own stop ends the link loops",
                           rule && loops, $"rule={rule} loopsAsk={loops}"));
                }

                // ES-D3: a failed post keeps its batch, in order, and resends it first; endless refusals are dropped.
                var held = new DiscordCoordinatorLink.Held<int>();
                var q = new System.Collections.Concurrent.ConcurrentQueue<int>(new[] { 1, 2, 3 });
                var seen = new List<string>();
                System.Threading.Tasks.Task<bool> Post(List<int> b, bool ok) { seen.Add(string.Join("", b)); return System.Threading.Tasks.Task.FromResult(ok); }
                int failed = DiscordCoordinatorLink.SendHeldAsync(held, q, "x", b => Post(b, false)).GetAwaiter().GetResult();
                q.Enqueue(4);
                int sent = DiscordCoordinatorLink.SendHeldAsync(held, q, "x", b => Post(b, true)).GetAwaiter().GetResult();
                bool kept = failed == -1 && sent == 4 && seen.Count == 2 && seen[0] == "123" && seen[1] == "1234" && held.Items.Count == 0;
                q.Enqueue(9);
                for (int i = 0; i < DiscordCoordinatorLink.MaxRefusals; i++) DiscordCoordinatorLink.SendHeldAsync(held, q, "x", b => Post(b, false)).GetAwaiter().GetResult();
                bool bounded = held.Items.Count == 0 && held.Refusals == 0;
                r.Add(("Discord: a coordinator post that fails keeps its batch in order and resends it; a batch refused every time is dropped",
                       kept && bounded, $"posts=[{string.Join(" ", seen)}] failed={failed} sent={sent} heldAfterRefusals={held.Items.Count}"));

                // ES-D7: a coordinator post hands back the id the coordinator gave it, so the next refresh edits, not re-posts.
                var post = new Kmh.Discord.Wire.KmhDiscordOutbound { Op = Kmh.Discord.Wire.KmhDiscordOp.Post };
                var edit = new Kmh.Discord.Wire.KmhDiscordOutbound { Op = Kmh.Discord.Wire.KmhDiscordOp.Edit, MessageId = 77 };
                var gone = new Kmh.Discord.Wire.KmhDiscordOutbound { Op = Kmh.Discord.Wire.KmhDiscordOp.Edit, MessageId = 88 };
                var ids = new[] { post, edit, gone }.Select(DiscordCoordinatorLink.EnqueueForId).ToList();
                DiscordCoordinatorLink.ClearOutboxForTest();
                DiscordCoordinatorLink.Settle(new List<Kmh.Discord.Wire.KmhDiscordOutbound> { post, edit, gone }, new List<Kmh.Discord.Wire.KmhDiscordOutboundResult>
                {
                    new Kmh.Discord.Wire.KmhDiscordOutboundResult { Ok = true, MessageId = 555 },
                    new Kmh.Discord.Wire.KmhDiscordOutboundResult { Error = "rate limited" },
                    new Kmh.Discord.Wire.KmhDiscordOutboundResult { Error = Kmh.Discord.Wire.KmhDiscordError.MessageGone },
                });
                bool idsBack = ids.All(t => t.IsCompleted) && ids[0].Result == 555 && ids[1].Result == 77 && ids[2].Result == 0;
                bool bridgeWaits = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordBridge", "PostOrEditFilesAsync").Contains("EnqueueForId");
                r.Add(("Discord: a coordinator post returns the coordinator's message id; a refused edit keeps its id, a gone message reads 0",
                       idsBack && bridgeWaits, $"ids={string.Join(",", ids.Select(t => t.IsCompleted ? t.Result.ToString() : "pending"))} bridgeWaits={bridgeWaits}"));

                // Direct mode the same way: the showcase sweep edits only, and a cleared id orphans the message for good.
                System.Threading.Tasks.Task<global::Discord.IMessage> Fails(System.Exception ex) => System.Threading.Tasks.Task.FromException<global::Discord.IMessage>(ex);
                global::Discord.Net.HttpException Http(System.Net.HttpStatusCode code, int discordCode) => new global::Discord.Net.HttpException(code, null, (global::Discord.DiscordErrorCode)discordCode);
                ulong Edit(System.Func<System.Threading.Tasks.Task<global::Discord.IMessage>> lookup, bool postIfMissing)
                    => DiscordBridge.EditInPlaceAsync(lookup, 42, 7, "selftest", null, postIfMissing).GetAwaiter().GetResult();
                ulong outage  = Edit(() => Fails(new System.TimeoutException("selftest")), false);
                ulong refused = Edit(() => Fails(Http(System.Net.HttpStatusCode.Forbidden, 50013)), false);
                ulong deleted = Edit(() => System.Threading.Tasks.Task.FromResult<global::Discord.IMessage>(null), false);
                ulong raced   = Edit(() => Fails(Http(System.Net.HttpStatusCode.NotFound, 10008)), false);
                ulong posting = Edit(() => Fails(new System.TimeoutException("selftest")), true);
                r.Add(("Discord: a direct-mode edit that fails keeps the message id unless Discord says the message is gone",
                       outage == 42 && refused == 42 && deleted == 0 && raced == 0 && posting == 0,
                       $"outage={outage} refused={refused} deleted={deleted} deletedMidEdit={raced} postingCallerAfterOutage={posting} (42 = kept)"));

                bool outageRetried = DiscordBridge.RetriesStart(new System.Net.Http.HttpRequestException("selftest"))
                                  && DiscordBridge.RetriesStart(new System.TimeoutException("selftest"))
                                  && DiscordBridge.RetriesStart(Http(System.Net.HttpStatusCode.ServiceUnavailable, 0));
                bool tokenNotRetried = !DiscordBridge.RetriesStart(Http(System.Net.HttpStatusCode.Unauthorized, 0))
                                    && !DiscordBridge.RetriesStart(new System.ArgumentException("selftest"));
                bool backoff = DiscordBridge.StartRetryDelay(1).TotalSeconds == 15 && DiscordBridge.StartRetryDelay(2).TotalSeconds == 30
                            && DiscordBridge.StartRetryDelay(50).TotalSeconds == 300;
                bool startRetries = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordBridge", "Start").Contains("RetriesStart");
                r.Add(("Discord: a bot that cannot reach Discord at start keeps retrying with a capped wait; a refused token is not retried",
                       outageRetried && tokenNotRetried && backoff && startRetries,
                       $"outage retried={outageRetried} token not retried={tokenNotRetried} backoff 15/30/cap 300={backoff} start retries={startRetries}"));

                // ES-D6: the quest board reply lands in a shared channel, so it shows the public view, never the caller's.
                List<string> quests = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordBrowseCommands", "HandleQuests");
                r.Add(("Discord: !kmh-quests shows only public quests, whoever asks",
                       quests.Contains("BuildSnapshot") && !quests.Contains("LinkedUsername"), string.Join(",", quests.Where(n => n.Contains("Snapshot") || n.Contains("Linked")))));
            }

            {
                const string Slash = "KMHServerAddon.Features.Discord.DiscordDirectSlash";
                List<string> handler = Maintenance.KmhIlReader.CallsMadeBy(Slash, "HandleAsync");
                bool offGateway = handler.Contains("RunDeferredAsync") && handler.Contains("Run") && !handler.Contains("ExecuteAsync")
                               && Maintenance.KmhIlReader.CallsMadeBy(Slash, "RunDeferredAsync").Contains("ExecuteAsync");
                r.Add(("Discord: a slash command runs off the gateway task once it is deferred", offGateway,
                       $"handler calls: {string.Join(",", handler.FindAll(n => n.Contains("Async") || n == "Run"))}"));
            }

            {
                int before = DiscordItemIconMap.CachedForTest;
                for (int i = 0; i < 300; i++) DiscordItemIconMap.EmojiFor("some typed text " + i + " <with> spaces");
                int afterTyped = DiscordItemIconMap.CachedForTest;
                DiscordItemIconMap.EmojiFor("Steel");
                bool defCached = DiscordItemIconMap.CachedForTest <= before + 1 && DiscordItemIconMap.EmojiFor("Steel") == "⚙";
                bool queryCapped = DiscordBrowseCommands.CapQuery(new string('q', 5000)).Length == Util.KmhSafe.MaxLabelLength;
                for (int i = 0; i < DiscordItemIconMap.MaxCached + 50; i++) DiscordItemIconMap.EmojiFor("SelftestEmojiDef_" + i);
                bool bounded = DiscordItemIconMap.CachedForTest <= DiscordItemIconMap.MaxCached;
                bool ok = afterTyped == before && defCached && queryCapped && bounded && DiscordItemIconMap.MaxCached <= 10_000;
                r.Add(("Discord: an item search caches emoji for real def names only and cuts an overlong query", ok,
                       $"typedCached={afterTyped - before} defCached={defCached} queryCapped={queryCapped} cached={DiscordItemIconMap.CachedForTest} (cap {DiscordItemIconMap.MaxCached})"));
            }

            {
                string trace = "System.Exception: boom " + new string('x', 4200);
                List<string> blocks = DiscordConsoleFeed.Blocks(new[] { "short line", trace, "after" }, DiscordConsoleFeed.BlockChars);
                bool fit = blocks.TrueForAll(b => b.Length > 0 && b.Trim().Length > 0 && b.Length <= DiscordConsoleFeed.BlockChars);
                string joined = string.Concat(blocks).Replace("\n", "");
                bool whole = joined.Contains("short line") && joined.Contains("after") && joined.Replace("short line", "").Replace("after", "") == trace;
                bool noneEmpty = DiscordConsoleFeed.Blocks(new string[0], DiscordConsoleFeed.BlockChars).Count == 0
                              && DiscordConsoleFeed.Blocks(new[] { "", "   ", null }, DiscordConsoleFeed.BlockChars).Count == 0;
                r.Add(("Discord: a console line longer than one message is split to fit, never lost or posted as an empty block",
                       fit && whole && noneEmpty, $"blocks={blocks.Count} fit={fit} whole={whole} noneEmpty={noneEmpty}"));
            }

            {
                string forged = DiscordChatBridge.ForRwtChat("hi\n<color=red>[CONSOLE]</color> <size=99>x</size> &FF0000red", 256);
                bool inert = !forged.Contains("\n") && !forged.Contains("<c") && !forged.Contains("</") && !forged.Contains("<s")
                          && !forged.Contains("[C") && !forged.Contains("&F") && forged.Contains("CONSOLE");
                bool capped = DiscordChatBridge.ForRwtChat(new string('n', 80), 32).Length <= 32;
                DiscordChatBridge.ResetQueueForTest();
                DiscordChatBridge.EnqueueForTest("one"); DiscordChatBridge.EnqueueForTest("two"); DiscordChatBridge.EnqueueForTest("three");
                bool ordered = DiscordChatBridge.TakeBatch() == "one\ntwo\nthree" && DiscordChatBridge.TakeBatch() == null;
                List<string> relay = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordChatBridge", "RelayInGameToDiscord");
                bool queued = relay.Contains("EnqueueOrdered") && !relay.Contains("PostToChannel");
                bool ok = inert && capped && ordered && queued;
                r.Add(("Discord: chat bridged into RWT is one inert line, and in-game chat goes out to Discord in order", ok,
                       $"inert={inert} nameCapped={capped} ordered={ordered} queued={queued} '{forged.Replace("\u200B", "+")}'"));
            }

            {
                string got = AdminCommands.ConsoleExecutor.CaptureForTest(
                    () => { AdminCommands.ConsoleExecutor.Capture("mine", Printer.Verbosity.Normal); AdminCommands.ConsoleExecutor.Capture("chatty", Printer.Verbosity.Extreme); },
                    () => AdminCommands.ConsoleExecutor.Capture("theirs", Printer.Verbosity.Normal));
                bool wired = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.AdminCommands.ConsoleExecutor", "Run").Contains("Capture");
                bool ok = got.Contains("mine") && !got.Contains("theirs") && !got.Contains("chatty") && wired;
                r.Add(("Discord: a console run captures its own thread's lines at the console's verbosity, not every thread's", ok,
                       $"captured='{got.Replace("\r", "").Replace("\n", "|")}' wired={wired}"));
            }

            // Keep-alive lines are Ludicrous: passed at every verbosity, two per player a second fill the feed and push real lines out.
            {
                var cfgProp = typeof(Master).GetProperty("ServerConfig", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                object saved = cfgProp.GetValue(null);
                System.Reflection.MethodInfo rwt = typeof(Master).Assembly.GetTypes()
                    .Select(t => t.GetMethod("CheckIfShouldPrint", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static,
                                             null, new[] { typeof(Printer.Verbosity) }, null))
                    .FirstOrDefault(m => m != null);
                var wrong = new List<string>();
                try
                {
                    object cfg = saved ?? System.Activator.CreateInstance(cfgProp.PropertyType);
                    cfgProp.SetValue(null, cfg);
                    var verb = cfgProp.PropertyType.GetProperty("Verbosity");
                    object was = verb.GetValue(cfg);
                    try
                    {
                        for (int level = 0; level <= 3; level++)
                        {
                            verb.SetValue(cfg, level);
                            foreach (Printer.Verbosity v in System.Enum.GetValues(typeof(Printer.Verbosity)))
                            {
                                bool want = (int)v <= level;
                                bool got = DiscordConsoleFeed.PassesVerbosity(v);
                                bool rwtSays = rwt == null ? want : (bool)rwt.Invoke(null, new object[] { v });
                                if (got != want || got != rwtSays) wrong.Add($"{v}@{level}={got}");
                            }
                        }
                    }
                    finally { verb.SetValue(cfg, was); }
                }
                finally { cfgProp.SetValue(null, saved); }
                r.Add(("Discord: the console feed passes a line only at the verbosity where RWT's console prints it",
                       wrong.Count == 0, $"wrong=[{string.Join(",", wrong)}] rwtFilter={(rwt == null ? "absent" : rwt.DeclaringType.Name)}"));
            }

            {
                var staff = new Identity.StaffConfig { Owners = new List<string> { "Bill" }, Moderators = new List<string> { "Ann" } };
                bool ownerSafe = DiscordSlashCommands.StaffBanRefusal("Bill", "", false, staff) != null
                              && DiscordSlashCommands.StaffBanRefusal("Ann", "", false, staff) != null;
                bool adminMay = DiscordSlashCommands.StaffBanRefusal("Bill", "", true, staff) == null;
                bool playerFine = DiscordSlashCommands.StaffBanRefusal("Bob", "203.0.113.9:1234", false, staff) == null;
                bool loopback = DiscordSlashCommands.StaffBanRefusal("Bob", "127.0.0.1:5000", true, staff) != null
                             && DiscordSlashCommands.StaffBanRefusal("Bob", "[::1]:5000", true, staff) != null;
                bool wired = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordSlashCommands", "DoBan").Contains("StaffBanRefusal");
                bool ok = ownerSafe && adminMay && playerFine && loopback && wired;
                r.Add(("Discord: a moderator cannot ban the owner or staff, and nobody can ban the loopback address", ok,
                       $"staffProtected={ownerSafe} adminMay={adminMay} playerBannable={playerFine} loopbackRefused={loopback} wired={wired}"));
            }

            string spoof = "hello\n**Admin**: the server is moving, join discord.gg/evil";
            string body  = DiscordText.SafeRelayBody(spoof);
            r.Add(("Discord: relay body cannot open a new line",
                   !body.Contains("\n") && !body.Contains("\r"), body));

            r.Add(("Discord: relay body keeps markdown readable",
                   DiscordText.SafeRelayBody("*hi*") == "*hi*", ""));

            // A text label, because Discord still renders [label](<url>) as a masked link once the url is wrapped.
            string relayMasked = DiscordText.SafeRelayBody("[Colony Nexus](https://evil.example/x) see https://a.example/b");
            string invite = DiscordText.SafeRelayBody("join discord.gg/evil or discordapp.com/invite/evil");
            r.Add(("Discord: relay body shows no masked link, unfurls no link and carries no live invite",
                   !relayMasked.Contains("](") && relayMasked.Contains("<https://evil.example/x>") && relayMasked.Contains("<https://a.example/b>")
                   && !invite.Contains("discord.gg/") && !invite.Contains("discordapp.com/invite/"), relayMasked + " | " + invite));

            string relayed = KmhChatDiscordBridge.LineFor("bob", "my box is 203.0.113.9");
            r.Add(("Discord: a relayed chat line is redacted before its batch is measured",
                   !relayed.Contains("203.0.113.9"), relayed));

            r.Add(("Discord: relay body defuses @everyone",
                   !DiscordText.SafeRelayBody("@everyone").Contains("@everyone")
                   && DiscordText.SafeRelayBody("@everyone").Contains("@" + Zwsp), ""));
            r.Add(("Discord: name defuses @everyone",
                   !DiscordText.SafeName("@everyone").Contains("@everyone"), ""));

            r.Add(("Discord: name cannot inject markdown",
                   DiscordText.SafeName("**Admin**") == "\\*\\*Admin\\*\\*", DiscordText.SafeName("**Admin**")));
            r.Add(("Discord: name cannot break the line",
                   !DiscordText.SafeName("bob\nadmin").Contains("\n"), ""));

            r.Add(("Discord: CRLF and CR are flattened",
                   !DiscordText.OneLine("a\r\nb").Contains("\r")
                   && !DiscordText.OneLine("a\rb").Contains("\r")
                   && !DiscordText.OneLine("a\r\nb").Contains("\n"), ""));

            r.Add(("Discord: Escape is markdown-only",
                   DiscordText.Escape("a*b") == "a\\*b" && DiscordText.Escape("@x") == "@x", ""));

            // A colony or player name is free text, and Discord renders [text](url) as a link wherever it lands.
            string masked = DiscordText.SafeName("[Claim prize](https://evil.example)");
            r.Add(("Discord: a name cannot become a masked link", masked == "\\[Claim prize\\]\\(https://evil.example\\)", masked));

            string fenced = DiscordConsoleFeed.Block("player says ``` then ```` and `` ok");
            int fences = 0;
            for (int i = fenced.IndexOf("```", StringComparison.Ordinal); i >= 0; i = fenced.IndexOf("```", i + 3, StringComparison.Ordinal)) fences++;
            bool runFenced = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordSlashCommands", "DoConsoleRun").Contains("Block");
            r.Add(("Discord console feed: backticks in a console line cannot close the code block, in the feed or a console run",
                   fences == 2 && fenced.StartsWith("```\n", StringComparison.Ordinal) && fenced.EndsWith("\n```", StringComparison.Ordinal) && runFenced,
                   fenced.Replace("\n", " / ") + $" runFenced={runFenced}"));

            r.Add(("Discord: null and empty are safe",
                   DiscordText.SafeName(null) == "" && DiscordText.SafeRelayBody(null) == ""
                   && DiscordText.OneLine(null) == "" && DiscordText.NoMentions(null) == "", ""));

            // An unrecognised sort falls back to the default, so a key missing from the vocabulary is otherwise invisible.
            r.Add(("Discord: every leaderboard sort key survives normalisation, and aliases land on a real one",
                   AllSortsRoundTrip()
                   && DiscordLeaderboardBuilder.NormalizeSort("activetime") == "active"
                   && DiscordLeaderboardBuilder.NormalizeSort("notafk") == "active"
                   && DiscordLeaderboardBuilder.NormalizeSort("nonsense") == DiscordLeaderboardBuilder.DefaultSort, ""));

            Live(r);
            return r;
        }

        // Records what would have gone to Discord, and hands out message ids as Discord would.
        private sealed class Recorder : IDiscordLiveSink
        {
            public readonly List<(ulong Channel, ulong Message, string Content, byte[] File, bool PostIfMissing)> Calls
                = new List<(ulong, ulong, string, byte[], bool)>();
            public ulong NextId = 100;
            public bool Fail;

            public Task<ulong> PostOrEditAsync(ulong channelId, ulong messageId, string content,
                                               IReadOnlyList<(string Name, byte[] Bytes)> files, bool postIfMissing)
            {
                Calls.Add((channelId, messageId, content, files != null && files.Count > 0 ? files[0].Bytes : null, postIfMissing));
                if (Fail) return Task.FromResult(0UL);
                return Task.FromResult(messageId != 0 ? messageId : ++NextId);
            }

            public Task<ulong> PostAsync(ulong channelId, string content, IReadOnlyList<ulong> pingRoles)
            {
                Calls.Add((channelId, 0, content, null, true));
                return Task.FromResult(++NextId);
            }
        }

        private static void Live(List<(string Name, bool Ok, string Detail)> r)
        {
            void Check(string name, Func<(bool ok, string detail)> probe)
            {
                try { (bool ok, string detail) = probe(); r.Add((name, ok, detail)); }
                catch (Exception ex) { r.Add((name, false, $"threw {ex.GetType().Name}: {ex.Message}")); }
            }
            Leaderboards.LeaderboardEngine.Inputs Standings()
            {
                var inputs = new Leaderboards.LeaderboardEngine.Inputs { Season = 2, Now = new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc) };
                inputs.Players.Add(new PlayerStats.Dto.PlayerLeaderboardEntry { Username = "Ann", SalesEarned = 300 });
                inputs.Players.Add(new PlayerStats.Dto.PlayerLeaderboardEntry { Username = "Bea", SalesEarned = 200 });
                return inputs;
            }
            DiscordConfig Cfg()
            {
                var cfg = new DiscordConfig { Enabled = true };
                cfg.Channels.Leaderboard = "111111111111111111";
                cfg.Live.LeaderboardBoards = new[] { "auto" };
                return cfg;
            }
            // Each run gets its own state files, so nothing here touches the runner's KMH-Data.
            T Sandboxed<T>(Func<T> body)
            {
                string dir = Path.Combine(Path.GetTempPath(), "kmh-discord-live-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                Directory.CreateDirectory(dir);
                DiscordLeaderboardState.PathForTest = Path.Combine(dir, "LeaderboardState.json");
                DiscordLiveState.PathForTest = Path.Combine(dir, "LiveState.json");
                DiscordLeaderboardPoster.InputsForTest = Standings;
                DiscordLeaderboardPoster.ImageForTest = b => ("leaderboard-" + b.Key + ".png", new byte[] { 1, 2, 3 });
                try { DiscordLive.ReloadStateForTest(); return body(); }
                finally
                {
                    DiscordLeaderboardState.PathForTest = null;
                    DiscordLiveState.PathForTest = null;
                    DiscordLeaderboardPoster.InputsForTest = null;
                    DiscordLeaderboardPoster.ImageForTest = null;
                    DiscordLive.ReloadStateForTest();
                    try { Directory.Delete(dir, true); } catch (Exception) { }
                }
            }
            void Tick(DiscordConfig cfg, DateTime at, Recorder rec) => DiscordLive.RunTickAsync(cfg, at, rec, true, false).GetAwaiter().GetResult();

            Check("Discord live board: at the turn of the day the old message gets its final edit, then a new one is posted", () => Sandboxed(() =>
            {
                DiscordConfig cfg = Cfg();
                var rec = new Recorder();
                Tick(cfg, new DateTime(2026, 10, 15, 23, 40, 0, DateTimeKind.Utc), rec);
                Tick(cfg, new DateTime(2026, 10, 15, 23, 50, 0, DateTimeKind.Utc), rec);
                Tick(cfg, new DateTime(2026, 10, 16, 0, 0, 30, DateTimeKind.Utc), rec);
                if (rec.Calls.Count != 3) return (false, $"{rec.Calls.Count} call(s): " + string.Join(" | ", rec.Calls.ConvertAll(c => $"{c.Message}:{c.Content}")));
                var first = rec.Calls[0]; var final = rec.Calls[1]; var next = rec.Calls[2];
                bool ok = first.Message == 0 && first.Content.Contains("live · updates every 15 min · final at 00:00 UTC") && first.File != null
                       && final.Message == 101 && !final.PostIfMissing && final.Content == "**Trade earnings** · final for 15 Oct 2026" && final.File != null
                       && next.Message == 0 && next.Content.Contains("final at 00:00 UTC") && DiscordLive.BoardsForTest.Slot("auto").MessageId == 102;
                return (ok, $"post #{first.Message} '{first.Content}' / final on #{final.Message} '{final.Content}' / then #{next.Message}");
            }));

            Check("Discord live board: a restart carries on editing the same day's message instead of posting a second", () => Sandboxed(() =>
            {
                DiscordConfig cfg = Cfg();
                var rec = new Recorder();
                Tick(cfg, new DateTime(2026, 10, 15, 9, 0, 0, DateTimeKind.Utc), rec);
                DiscordLive.ReloadStateForTest();
                Tick(cfg, new DateTime(2026, 10, 15, 9, 20, 0, DateTimeKind.Utc), rec);
                bool ok = rec.Calls.Count == 2 && rec.Calls[0].Message == 0 && rec.Calls[1].Message == 101 && rec.Calls[1].PostIfMissing;
                return (ok, string.Join(" | ", rec.Calls.ConvertAll(c => $"#{c.Message}")));
            }));

            Check("Discord live board: nobody ranked posts nothing, and the posted image is a real PNG over 1 KB", () => Sandboxed(() =>
            {
                DiscordConfig cfg = Cfg();
                var rec = new Recorder();
                DiscordLeaderboardPoster.InputsForTest = () => new Leaderboards.LeaderboardEngine.Inputs();
                Tick(cfg, new DateTime(2026, 10, 15, 9, 0, 0, DateTimeKind.Utc), rec);
                int emptyCalls = rec.Calls.Count;
                DiscordLeaderboardPoster.InputsForTest = Standings;
                DiscordLeaderboardPoster.ImageForTest = null;
                Tick(cfg, new DateTime(2026, 10, 15, 9, 1, 0, DateTimeKind.Utc), rec);
                byte[] png = rec.Calls.Count == 1 ? rec.Calls[0].File : null;
                bool isPng = png != null && png.Length > 1024 && png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47;
                return (emptyCalls == 0 && isPng, $"calls with nobody ranked={emptyCalls}; image {(png == null ? "none" : png.Length + " bytes")}");
            }));

            Check("Discord activity log: one line per event, names unable to ping or format, the time in UTC", () =>
            {
                DateTime at = new DateTime(2026, 10, 15, 12, 4, 0, DateTimeKind.Utc);
                string listed = DiscordActivityLog.Listed(at, "@everyone", 47, "Wood *log*\nfake line", 1);
                string bought = DiscordActivityLog.Bought(at.AddMinutes(2), "KNAPPE0", 3, "Steel", 15, "Sim<@123>Otis");
                bool ok = listed == "🛒 12:04 @" + Zwsp + "everyone listed 47× Wood \\*log\\* fake line @ 1s"
                       && bought == "💰 12:06 KNAPPE0 bought 3× Steel for 15s from Sim<@" + Zwsp + "123>Otis";
                return (ok, listed + " / " + bought);
            });

            Check("Discord activity log: lines fill one message under Discord's limit, then a part 2 starts", () =>
            {
                DiscordActivityLog.ResetForTest();
                var state = new DiscordLiveState();
                var rec = new Recorder();
                DateTime at = new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc);
                for (int i = 0; i < 40; i++)
                    DiscordActivityLog.Enqueue(222, DiscordActivityLog.Listed(at, "Seller" + i, i + 1, "A fairly long item label number " + i, 10));
                DiscordActivityLog.FlushAsync(state, at, 0, rec, true).GetAwaiter().GetResult();
                DiscordActivityLog.ResetForTest();
                bool under = rec.Calls.TrueForAll(c => c.Content.Length <= DiscordCompactText.MaxChars);
                bool parts = rec.Calls.Count >= 2 && rec.Calls[0].Message == 0 && rec.Calls[1].Message == 0
                          && rec.Calls[1].Content.Contains("part 2") && rec.Calls[rec.Calls.Count - 1].Content.Contains("Seller39");
                int total = 0;
                foreach (var c in rec.Calls) total += c.Content.Split('\n').Length - 1;
                return (under && parts && total == 40, $"{rec.Calls.Count} message(s), longest {rec.Calls.ConvertAll(c => c.Content.Length).DefaultIfEmpty(0).Max()} chars, {total} line(s)");
            });

            Check("Discord activity log: a burst inside the edit gap waits for the next flush and lands in the same message", () =>
            {
                DiscordActivityLog.ResetForTest();
                var state = new DiscordLiveState();
                var rec = new Recorder();
                DateTime at = new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc);
                DiscordActivityLog.Enqueue(333, "first");
                DiscordActivityLog.FlushAsync(state, at, 0, rec, true).GetAwaiter().GetResult();
                DiscordActivityLog.Enqueue(333, "second");
                DiscordActivityLog.FlushAsync(state, at.AddSeconds(5), 0, rec, true).GetAwaiter().GetResult();
                int during = rec.Calls.Count;
                DiscordActivityLog.FlushAsync(state, at.AddSeconds(30), 0, rec, true).GetAwaiter().GetResult();
                DiscordActivityLog.ResetForTest();
                bool ok = during == 1 && rec.Calls.Count == 2 && rec.Calls[0].Message == 0 && rec.Calls[1].Message == 101
                       && rec.Calls[1].Content.EndsWith("first\nsecond", StringComparison.Ordinal);
                return (ok, $"calls inside the gap={during}, after={rec.Calls.Count}");
            });

            Check("Discord activity log: lines Discord refused are kept for the next flush, not lost", () =>
            {
                DiscordActivityLog.ResetForTest();
                var state = new DiscordLiveState();
                var rec = new Recorder { Fail = true };
                DateTime at = new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc);
                DiscordActivityLog.Enqueue(444, "kept one");
                DiscordActivityLog.Enqueue(444, "kept two");
                DiscordActivityLog.FlushAsync(state, at, 0, rec, true).GetAwaiter().GetResult();
                rec.Fail = false;
                DiscordActivityLog.FlushAsync(state, at.AddSeconds(30), 0, rec, true).GetAwaiter().GetResult();
                DiscordActivityLog.ResetForTest();
                bool ok = rec.Calls.Count == 2 && rec.Calls[1].Content.EndsWith("kept one\nkept two", StringComparison.Ordinal)
                       && state.Logs.Count == 1 && state.Logs[0].MessageId == 101;
                return (ok, $"{rec.Calls.Count} call(s); retried: {(rec.Calls.Count > 1 ? rec.Calls[1].Content.Replace("\n", " / ") : "nothing")}");
            });

            Check("Discord status: one compact message names what an owner must see, and says when persistence is degraded", () =>
            {
                var f = new DiscordAdminStatus.Facts
                {
                    People = 3, Simulated = 30, Uptime = new TimeSpan(2, 4, 12, 0), Build = "1.3.1 (rel-279)",
                    PersistenceOk = false, PersistenceDetail = "Persistence: 1 unwritable, 2 unsaved/retrying",
                    Backup = "15 Oct 12:00 UTC (scheduled) · OK", Global = "live · last heartbeat 12:41 UTC", OpenReports = 2,
                    Discord = "connected · no send errors",
                };
                string text = DiscordAdminStatus.Compose(f, DiscordAdminStatus.LiveHeader(new DateTime(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc),
                                                                                        new DateTime(2026, 10, 15, 12, 45, 0, DateTimeKind.Utc)));
                string[] lines = text.Split('\n');
                bool ok = lines.Length == 8 && lines[0].Contains("final at 00:00 UTC") && lines[1] == "👥 Online: 3 people · 30 simulated"
                       && lines[2].StartsWith("⏱️ Up 2d 4h 12m · Colony Nexus 1.3.1 \\(rel-279\\)", StringComparison.Ordinal)
                       && lines[3].Contains("DEGRADED") && lines[3].Contains("1 unwritable") && lines[6] == "📝 Open reports: 2"
                       && text.Length <= DiscordCompactText.MaxChars;
                return (ok, text.Replace("\n", " / "));
            });

            Check("Discord alerts: a condition alerts once, says when it clears, and the channel's hourly budget holds", () =>
            {
                var m = new DiscordAlerts.Memory();
                DateTime at = new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc);
                var bad = new DiscordAlerts.Inputs { PersistenceDegraded = true, PersistenceDetail = "1 unwritable" };
                int first = DiscordAlerts.Evaluate(bad, m, at).Count;
                int again = DiscordAlerts.Evaluate(bad, m, at.AddMinutes(1)).Count;
                List<string> cleared = DiscordAlerts.Evaluate(new DiscordAlerts.Inputs(), m, at.AddMinutes(2));
                int reminder = DiscordAlerts.Evaluate(bad, m, at.AddHours(7)).Count;
                var noisy = new DiscordAlerts.Inputs();
                for (int i = 0; i < 20; i++) noisy.ErrorBursts.Add(("Source" + i, 6, "boom @here"));
                List<string> burst = DiscordAlerts.Evaluate(noisy, new DiscordAlerts.Memory(), at);
                bool ok = first == 1 && again == 0 && cleared.Count == 1 && cleared[0].Contains("recovered") && reminder == 1
                       && burst.Count == DiscordAlerts.MaxPerHour && !burst[0].Contains("@here");
                return (ok, $"first={first} again={again} cleared={cleared.Count} reminder={reminder} burst={burst.Count}");
            });

            Check("Discord alerts: the error tally finds a source failing over and over, not scattered noise", () =>
            {
                Diagnostics.KmhErrorTally.ResetForTest();
                DateTime at = new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc);
                for (int i = 0; i < 5; i++) Diagnostics.KmhErrorTally.Note("Persistence: save FAILED for Guilds.json (" + i + ")", at.AddSeconds(i));
                Diagnostics.KmhErrorTally.Note("Discord: one failure", at);
                var hot = Diagnostics.KmhErrorTally.Bursts(at.AddMinutes(1), DiscordAlerts.ErrorWindow, DiscordAlerts.ErrorBurst);
                var later = Diagnostics.KmhErrorTally.Bursts(at.AddMinutes(11), DiscordAlerts.ErrorWindow, DiscordAlerts.ErrorBurst);
                Diagnostics.KmhErrorTally.ResetForTest();
                bool ok = hot.Count == 1 && hot[0].Source == "Persistence" && hot[0].Count == 5 && later.Count == 0;
                return (ok, string.Join(", ", hot.ConvertAll(h => $"{h.Source}x{h.Count}")) + $" / after the window: {later.Count}");
            });

            Check("Discord replies: a card becomes compact text that cannot ping and unfurls no link", () =>
            {
                var card = new Kmh.Discord.Wire.KmhEmbedSpecBuilder().WithTitle("Search: @everyone")
                    .WithDescription("See https://example.org/x and [page](https://example.org/y)")
                    .AddField("Listing", "#12", true).AddField("Seller", "Ann", true).WithFooter("2 listings").Build();
                string text = DiscordCompactText.Render(card);
                bool ok = text == "**Search: @" + Zwsp + "everyone**\nSee <https://example.org/x> and [page](<https://example.org/y>)\n"
                                + "**Listing:** #12 · **Seller:** Ann\n-# 2 listings";
                return (ok, text.Replace("\n", " / "));
            });
        }

        private static bool AllSortsRoundTrip()
        {
            foreach (string key in DiscordLeaderboardBuilder.SupportedSorts)
                if (DiscordLeaderboardBuilder.NormalizeSort(key) != key) return false;
            return true;
        }
    }
}
