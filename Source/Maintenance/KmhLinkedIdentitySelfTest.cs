using System;
using System.Collections.Generic;
using KMHServerAddon.Features.Global;
using KMHServerAddon.Features.LinkedAccounts;
using KMHServerAddon.Persistence;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Maintenance
{
    // A Discord snowflake authenticates a mutation, so it has to name exactly one KMH account.
    internal static class KmhLinkedIdentitySelfTest
    {
        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();
            var before = LinkedAccountsStore.SnapshotForTest();
            var hadConfig = Features.Discord.DiscordBridge.Config;
            var hadOut = KmhRouter.OutboundForTest;
            try { Checks(r); }
            finally
            {
                LinkedAccountsStore.RestoreForTest(before);
                Features.Discord.DiscordBridge.SetConfigForTest(hadConfig);
                KmhRouter.OutboundForTest = hadOut;
                DiscordIdentity.ResetForTest();
            }
            return r;
        }

        // A bot that is configured and enabled, as on a server whose Discord is on; nothing here connects it.
        private static Features.Discord.DiscordConfig DiscordOnConfig()
        {
            var c = new Features.Discord.DiscordConfig();
            c.Bot.Token = "selftest-token-not-real";
            return c;
        }

        private static void Checks(List<(string, bool, string)> r)
        {
            bool discordOn = false;
            void Check(string name, Func<(bool ok, string detail)> probe)
            {
                try { (bool ok, string detail) = probe(); r.Add((name, ok, detail)); }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally
                {
                    LinkedAccountsStore.ResetForTest(); JsonFileStore.ClearFailureStateForTest();
                    DiscordIdentity.ResetForTest();
                    Features.Discord.DiscordBridge.SetConfigForTest(discordOn ? DiscordOnConfig() : new Features.Discord.DiscordConfig());
                }
            }

            const ulong Snowflake = 1234567890123456789UL;

            Check("Linked accounts: one snowflake cannot claim a second username", () =>
            {
                LinkedAccountsStore.ResetForTest();
                bool first  = LinkedAccountsStore.SetLink("alice", "alice#1", Snowflake, out _);
                bool second = LinkedAccountsStore.SetLink("bob", "alice#1", Snowflake, out string why);
                bool named  = !string.IsNullOrEmpty(why) && why.IndexOf("alice", StringComparison.OrdinalIgnoreCase) >= 0;
                bool bobFree = !LinkedAccountsStore.IsLinked("bob");
                bool ok = first && !second && named && bobFree;
                return (ok, ok ? "the second binding is refused and names who holds it"
                              : $"first={first}, secondRefused={!second}, saysWho={named}, bobUnlinked={bobFree}");
            });

            Check("Linked accounts: a player's own accepted Global link shows on their client only; paused, declined and other players' are left out", () =>
            {
                var acc = new GlobalDiscordLink { GlobalId = "g-alice", DiscordId = Snowflake.ToString(), DiscordUsername = "alice_dc", Consent = GlobalDiscordLink.Accepted };
                var sus = acc.Copy(); sus.GlobalId = "g-carol"; sus.DiscordId = "2234567890123456789"; sus.SuspendedAtUnix = 5;
                var dec = acc.Copy(); dec.GlobalId = "g-dave"; dec.DiscordId = "3234567890123456789"; dec.Consent = GlobalDiscordLink.Declined;
                bool set = LinkedAccountsStore.SetGlobalLink("alice", acc) && LinkedAccountsStore.SetGlobalLink("carol", sus)
                        && LinkedAccountsStore.SetGlobalLink("dave", dec);
                var shared = LinkedAccountsStore.BuildSnapshot();
                var a = LinkedAccountsStore.WithOwnGlobalLink(shared, "alice");
                bool own = a.Links.TryGetValue("alice", out string shownAs) && shownAs == "alice_dc";
                bool othersShared = ReferenceEquals(LinkedAccountsStore.WithOwnGlobalLink(shared, "bob"), shared) && !shared.Links.ContainsKey("alice");
                bool skipped = ReferenceEquals(LinkedAccountsStore.WithOwnGlobalLink(shared, "carol"), shared)
                            && ReferenceEquals(LinkedAccountsStore.WithOwnGlobalLink(shared, "dave"), shared);
                const string H = "KMHServerAddon.Features.LinkedAccounts.LinkedAccountsHandler";
                bool wired = KmhIlReader.CallsMadeBy(H, "SendSnapshotTo").Contains("WithOwnGlobalLink")
                          && KmhIlReader.CallsMadeBy(H, "BroadcastSnapshot").Contains("WithOwnGlobalLink");
                return (set && own && othersShared && skipped && wired,
                        $"set={set} own={own} ({shownAs}) othersShared={othersShared} skipped={skipped} wired={wired}");
            });

            Check("Linked accounts: relinking the same account is still allowed", () =>
            {
                LinkedAccountsStore.ResetForTest();
                LinkedAccountsStore.SetLink("alice", "alice#1", Snowflake, out _);
                // A Discord rename must not read as somebody else trying to take the account.
                bool again = LinkedAccountsStore.SetLink("alice", "alice#2", Snowflake, out string why);
                bool display = LinkedAccountsStore.TryGetLink("alice", out string shown) && shown == "alice#2";
                bool ok = again && display;
                return (ok, ok ? "the same identity may update its own display name" : $"accepted={again} ({why}), display={display}");
            });

            Check("Linked accounts: a duplicate already on disk resolves to nobody, not to whoever loads first", () =>
            {
                LinkedAccountsStore.ResetForTest();
                LinkedAccountsStore.SeedDuplicateForTest("alice", "bob", Snowflake);
                string who = LinkedAccountsStore.FindUsernameByDiscordId(Snowflake);
                // Deterministic: repeating it must not start naming one of them.
                string again = LinkedAccountsStore.FindUsernameByDiscordId(Snowflake);
                bool ok = who == null && again == null;
                return (ok, ok ? "an ambiguous identity is refused rather than resolved by dictionary order"
                              : $"resolved to '{who}' then '{again}'");
            });

            Check("Linked accounts: a link the disk refused is not reported as linked", () =>
            {
                LinkedAccountsStore.ResetForTest();
                bool claimed;
                using (JsonFileStore.FailWritesForTest(_ => "injected: disk full"))
                    claimed = LinkedAccountsStore.SetLink("alice", "alice#1", Snowflake, out _);
                // And nothing may be left behind in memory pretending the link exists.
                bool leftBehind = LinkedAccountsStore.IsLinked("alice")
                               || LinkedAccountsStore.DiscordIdFor("alice") != 0;
                bool ok = !claimed && !leftBehind;
                return (ok, ok ? "a failed write refuses the link and rolls it back"
                              : $"claimedSuccess={claimed}, leftInMemory={leftBehind}");
            });

            Check("Discord link: a used code only asks the player to confirm in game; nothing is linked until they do, then the Discord that used it is", () =>
            {
                LinkedAccountsStore.ResetForTest();
                string code = Features.Discord.DiscordLinkFlow.IssueCodeFor("selftest_link_a");
                bool used = Features.Discord.DiscordLinkFlow.Redeem(code, "lurker#1", "lurker", Snowflake, out string owner);
                bool linkedEarly = LinkedAccountsStore.IsLinked("selftest_link_a") || LinkedAccountsStore.FindUsernameByDiscordId(Snowflake) != null;
                bool usedTwice = Features.Discord.DiscordLinkFlow.Redeem(code, "other#2", "other", Snowflake + 1, out _);
                bool confirmed = Features.Discord.DiscordBridge.ConfirmLink("selftest_link_a", out string reply);
                bool linked = LinkedAccountsStore.DiscordIdFor("selftest_link_a") == Snowflake;
                bool ok = used && owner == "selftest_link_a" && !linkedEarly && !usedTwice && confirmed && linked;
                return (ok, $"used {used} for '{owner}', linked before confirm {linkedEarly}, second use {usedTwice}, confirmed {confirmed} ({reply}), linked to the user of the code {linked}");
            });

            Check("Discord link: another player cannot confirm it, and a new /kmh link or ten minutes cancels an unconfirmed request", () =>
            {
                LinkedAccountsStore.ResetForTest();
                Features.Discord.DiscordLinkFlow.Redeem(Features.Discord.DiscordLinkFlow.IssueCodeFor("selftest_link_a"), "lurker#1", "lurker", Snowflake, out _);
                bool otherPlayer = Features.Discord.DiscordBridge.ConfirmLink("selftest_link_b", out _);
                Features.Discord.DiscordLinkFlow.IssueCodeFor("selftest_link_a");
                bool afterNewCode = Features.Discord.DiscordBridge.ConfirmLink("selftest_link_a", out _);
                Features.Discord.DiscordLinkFlow.Redeem(Features.Discord.DiscordLinkFlow.IssueCodeFor("selftest_link_a"), "lurker#1", "lurker", Snowflake, out _);
                Features.Discord.DiscordLinkFlow.AgeConfirmationForTest("selftest_link_a", TimeSpan.FromMinutes(11));
                bool afterExpiry = Features.Discord.DiscordBridge.ConfirmLink("selftest_link_a", out _);
                bool ok = !otherPlayer && !afterNewCode && !afterExpiry && !LinkedAccountsStore.IsLinked("selftest_link_a") && !LinkedAccountsStore.IsLinked("selftest_link_b");
                return (ok, $"confirmed by another player {otherPlayer}, after a new code {afterNewCode}, after 11 minutes {afterExpiry}");
            });

            // Anyone can set a display name to match the player's; only the username and id tell the accounts apart.
            Check("Discord link: the in-game confirm prompt names the redeemer's username as received and the id, never a copyable display name", () =>
            {
                string who = Features.Discord.DiscordLinkFlow.Describe("thief_99", "0", Snowflake);
                string prompt = Features.Discord.Patches.Patch_PM_Chat_LinkCommands.PendingLinkPrompt(who);
                bool names = prompt.Contains("@thief_99") && prompt.Contains(Snowflake.ToString());
                bool oldStyle = Features.Discord.DiscordLinkFlow.Describe("name#1234", "", Snowflake).StartsWith("name#1234 (id ", StringComparison.Ordinal);
                string hidden = Features.Discord.DiscordLinkFlow.Describe("ab" + (char)0x200B + "cd", "0", Snowflake);
                bool unknown = hidden.Contains("unknown username") && hidden.Contains(Snowflake.ToString())
                            && Features.Discord.DiscordLinkFlow.Describe("", "0", Snowflake).Contains("unknown username");
                bool markup = !Features.Discord.DiscordLinkFlow.Describe("<b>x</b>", "0", Snowflake).Contains("<");
                bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordBridge", "HandleLink").Contains("Describe");
                bool idOnly = !Features.Discord.DiscordLinkFlow.Redeem(Features.Discord.DiscordLinkFlow.IssueCodeFor("selftest_link_a"), "Victim", "", 0, out _);
                bool ok = names && oldStyle && unknown && markup && wired && idOnly;
                return (ok, $"prompt='{prompt}' namesUsernameAndId={names} oldStyleKept={oldStyle} unprintable='{hidden}' markupInert={markup} redeemDescribes={wired} idlessRefused={idOnly}");
            });

            // N5: an old-style tag tells same-named accounts apart, and a look-alike letter is called out.
            Check("Discord link: the code prompt adds a discriminator other than 0 and flags a username that is not plain ASCII", () =>
            {
                string tagged = Features.Discord.DiscordLinkFlow.Describe("oldname", "4821", Snowflake);
                string zero = Features.Discord.DiscordLinkFlow.Describe("newname", "0", Snowflake);
                string zeros = Features.Discord.DiscordLinkFlow.Describe("newname", "0000", Snowflake);
                string junk = Features.Discord.DiscordLinkFlow.Describe("newname", "12a", Snowflake);
                string lookalike = Features.Discord.DiscordLinkFlow.Describe("p" + (char)0x0430 + "ul", "0", Snowflake);
                string plain = Features.Discord.DiscordLinkFlow.Describe("paul.b_2", "0", Snowflake);
                bool tag = tagged.StartsWith("oldname#4821 (id ", StringComparison.Ordinal) && zero.StartsWith("@newname (id ", StringComparison.Ordinal)
                        && zeros.StartsWith("@newname (id ", StringComparison.Ordinal) && junk.StartsWith("@newname (id ", StringComparison.Ordinal);
                bool marked = lookalike.Contains("not plain ASCII") && !plain.Contains("not plain ASCII") && !tagged.Contains("not plain ASCII");
                bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordBridge", "HandleLink").Contains("get_Discriminator");
                bool ok = tag && marked && wired;
                return (ok, $"tagged='{tagged}' zero='{zero}' zeros='{zeros}' junk='{junk}' lookalike='{lookalike}' plain='{plain}' handleLinkPassesTag={wired}");
            });

            Check("Discord link: LegacyCodeLinking off refuses new codes and their confirmation, and stops legacy links acting", () =>
            {
                LinkedAccountsStore.SetLink("selftest_link_a", "a#1", Snowflake, out _);
                string before = DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Act);
                Features.Discord.DiscordLinkFlow.Redeem(Features.Discord.DiscordLinkFlow.IssueCodeFor("selftest_link_b"), "b#1", "bee", Snowflake + 7, out _);
                Features.Discord.DiscordBridge.SetConfigForTest(new Features.Discord.DiscordConfig { LegacyCodeLinking = false });
                string after = DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Act);
                bool confirmed = Features.Discord.DiscordBridge.ConfirmLink("selftest_link_b", out string why);
                bool ok = before == "selftest_link_a" && after == null && !confirmed && !LinkedAccountsStore.IsLinked("selftest_link_b");
                return (ok, $"legacy acted as '{before}' while on, '{after ?? "(nobody)"}' when off; confirm when off={confirmed} ({why})");
            });

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            const long Hour = 3600, Day = 24 * Hour;
            // accountAge: since this player's last ticket here; checkAge: since Global last confirmed the Discord.
            GlobalDiscordLink Verified(string gid, ulong d, long accountAge, long checkAge, string consent = GlobalDiscordLink.Accepted)
                => new GlobalDiscordLink { GlobalId = gid, DiscordId = d.ToString(), DiscordUsername = "probe",
                                           AccountVerifiedAtUnix = now - accountAge, DiscordCheckedAtUnix = now - checkAge, Consent = consent };
            string G1 = new string('1', 32), G2 = new string('2', 32);
            System.Threading.Tasks.Task<DiscordIdentity.LookupAnswer> Answer(bool linked, ulong d)
                => System.Threading.Tasks.Task.FromResult(new DiscordIdentity.LookupAnswer { Answered = true, Linked = linked, DiscordId = linked ? d : 0, Username = "probe" });

            Check("SDK: DiscordDisplayFor names a player linked only through Global, and nothing for a player IsLinked calls unlinked", () =>
            {
                var api = new KMHServerAddon.Extensibility.LinkedAccountsApiImpl();
                LinkedAccountsStore.SetGlobalLink("selftest_gl", Verified(G1, Snowflake, 60, 60));
                var stale = Verified(G2, 2234567890123456789UL, 60, 60); stale.SuspendedAtUnix = now;
                LinkedAccountsStore.SetGlobalLink("selftest_paused", stale);
                bool viaGlobal = api.IsLinked("selftest_gl") && api.DiscordDisplayFor("selftest_gl") == "probe";
                bool paused = !api.IsLinked("selftest_paused") && api.DiscordDisplayFor("selftest_paused") == null;
                bool nobody = api.DiscordDisplayFor("selftest_nobody") == null;
                // A duplicated code link resolves to nobody, so its stored name must not be shown either.
                LinkedAccountsStore.SeedDuplicateForTest("selftest_dupa", "selftest_dupb", 3234567890123456789UL);
                bool dup = !api.IsLinked("selftest_dupa") && api.DiscordDisplayFor("selftest_dupa") == null;
                return (viaGlobal && paused && nobody && dup,
                        $"viaGlobal={viaGlobal} ({api.DiscordDisplayFor("selftest_gl")}) paused={paused} nobody={nobody} dup={dup}");
            });

            Check("Discord identity: an accepted verified link wins over a legacy link naming another account, and Global grants no role", () =>
            {
                LinkedAccountsStore.SetLink("selftest_alice", "a#1", Snowflake, out _);
                LinkedAccountsStore.SetGlobalLink("selftest_bob", Verified(G1, Snowflake, 60, 60));
                string acts = DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Act);
                string role = Features.Identity.StaffRegistry.Resolve("selftest_bob", Features.Identity.StaffConfig.Current, rwtAdmin: false);
                var req = new Kmh.Discord.Wire.KmhDiscordCommandRequest { UserId = Snowflake, IsGuildAdministrator = false };
                bool mod = Features.Discord.DiscordSlashCommands.IsMod(req, new Features.Discord.DiscordConfig());
                // Authority checks read Staff.json, RWT flags and role ids only; none of them asks who a Discord id is.
                var authority = new[] { ("KMHServerAddon.Features.Discord.DiscordSlashCommands", "IsMod"),
                                        ("KMHServerAddon.Features.Discord.DiscordSlashCommands", "RequireModeration"),
                                        ("KMHServerAddon.Features.Discord.DiscordSlashCommands", "RequireConsole"),
                                        ("KMHServerAddon.Features.Identity.StaffRegistry", "Resolve") };
                var leaks = new List<string>();
                foreach ((string t, string m) in authority)
                    foreach (string call in KmhIlReader.CallsMadeBy(t, m))
                        if (call == "PlayerFor" || call == "GlobalLinkFor" || call == "GlobalLinksNaming" || call == "IdFor" || call == "DiscordFor") leaks.Add(m + "->" + call);
                bool ok = acts == "selftest_bob" && role == Features.Identity.StaffRoles.None && !mod && leaks.Count == 0;
                return (ok, $"acts as '{acts}', staff role '{role}', moderator={mod}, authority reading identity: [{string.Join(",", leaks)}]");
            });

            // The account proof lasts 7 days for anything, the Discord proof 24 hours for act and 1 hour for economy.
            Check("Discord identity: act needs a ticket within 7 days and a Discord check within 24 hours; economy a check within the hour", () =>
            {
                string Who(long accountAge, long checkAge, string purpose, out string why)
                {
                    LinkedAccountsStore.SetGlobalLink("selftest_bob", Verified(G1, Snowflake, accountAge, checkAge));
                    return DiscordIdentity.PlayerFor(Snowflake, purpose, out why);
                }
                string act = Who(6 * Day, 23 * Hour, DiscordIdentity.Act, out _);
                string staleCheck = Who(Hour, 25 * Hour, DiscordIdentity.Act, out string whyCheck);
                string staleAccount = Who(8 * Day, 60, DiscordIdentity.Act, out string whyAccount);
                string economy = Who(Hour, 50 * 60, DiscordIdentity.Economy, out _);
                string staleEconomy = Who(Hour, 2 * Hour, DiscordIdentity.Economy, out string whyEconomy);
                string display = Who(6 * Day, 30 * Day, DiscordIdentity.Display, out _);
                LinkedAccountsStore.SetGlobalLink("selftest_bob", Verified(G1, Snowflake, 60, 60, GlobalDiscordLink.Declined));
                string declined = DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Display);
                bool ok = act == "selftest_bob" && staleCheck == null && whyCheck == DiscordIdentity.Unconfirmed
                       && staleAccount == null && whyAccount == DiscordIdentity.Rejoin && economy == "selftest_bob"
                       && staleEconomy == null && whyEconomy == DiscordIdentity.Unconfirmed && display == "selftest_bob" && declined == null;
                return (ok, $"act='{act}' check25h='{staleCheck}'({whyCheck}) account8d='{staleAccount}'({whyAccount}) "
                          + $"economy50m='{economy}' economy2h='{staleEconomy}'({whyEconomy}) display='{display}' declined='{declined}'");
            });

            // M3: only a ticket proves the game account; a lookup proves only the Discord account.
            Check("Discord identity: a confirming lookup renews only the Discord check, never the account proof, so a link 7 days past its last ticket stays refused", () =>
            {
                LinkedAccountsStore.SetGlobalLink("selftest_bob", Verified(G1, Snowflake, 6 * Day, 2 * Hour));
                DiscordIdentity.LookupForTest = (g, ct) => Answer(true, Snowflake);
                DiscordIdentity.ConfirmForEconomyAsync(Snowflake).GetAwaiter().GetResult();
                GlobalDiscordLink after = LinkedAccountsStore.GlobalLinkFor("selftest_bob");
                bool checkRenewed = after != null && now - after.DiscordCheckedAtUnix < 60;
                bool accountKept = after != null && after.AccountVerifiedAtUnix == now - 6 * Day;
                string economy = DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Economy);
                DiscordIdentity.NowForTest = () => now + 2 * Day;
                DiscordIdentity.ConfirmAsync(Snowflake, DiscordIdentity.Act).GetAwaiter().GetResult();
                string later = DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Act, out string why);
                // A ticket from the same player is what proves the account again; the Discord check then follows on demand.
                ServerClient s = new ServerClient(null, null, createListener: false);
                s.GetData<UserFile>(new UserFile { Username = "selftest_bob" });
                DiscordIdentity.OnVerifiedTicket(s, "selftest_bob", new KmhJoinTicket { Version = KmhJoinTicket.Version2, PlayerGlobalId = G1, DiscordLinked = true }, now + 2 * Day);
                DiscordIdentity.ConfirmAsync(Snowflake, DiscordIdentity.Act).GetAwaiter().GetResult();
                string rejoined = DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Act);
                DiscordIdentity.Forget(s);
                bool ok = checkRenewed && accountKept && economy == "selftest_bob" && later == null && why == DiscordIdentity.Rejoin
                       && rejoined == "selftest_bob";
                return (ok, $"checkRenewed={checkRenewed} accountProofUntouched={accountKept} economyNow='{economy}' after8days='{later}'({why}) afterAJoin='{rejoined}'");
            });

            Check("Discord identity: economy and act fail closed when Global cannot confirm, and never fall back to a legacy link the verified one governs", () =>
            {
                LinkedAccountsStore.SetLink("selftest_bob", "b#1", Snowflake, out _);
                LinkedAccountsStore.SetGlobalLink("selftest_bob", Verified(G1, Snowflake, Hour, 30 * Hour));
                DiscordIdentity.LookupForTest = (g, ct) => System.Threading.Tasks.Task.FromResult(DiscordIdentity.LookupAnswer.Failed("unreachable"));
                DiscordIdentity.ConfirmForEconomyAsync(Snowflake).GetAwaiter().GetResult();
                string economy = DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Economy, out string whyEconomy);
                string act = DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Act, out string whyAct);
                LinkedAccountsStore.SetGlobalLink("selftest_bob", Verified(G1, Snowflake, 9 * Day, 60));
                string expired = DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Display);
                bool kept = LinkedAccountsStore.GlobalLinkFor("selftest_bob") != null && LinkedAccountsStore.IsLinked("selftest_bob");
                bool ok = economy == null && whyEconomy == DiscordIdentity.Unconfirmed && act == null && whyAct == DiscordIdentity.Unconfirmed
                       && expired == null && kept;
                return (ok, $"economy='{economy}'({whyEconomy}) act='{act}'({whyAct}) adoptedLegacyAfterExpiry='{expired}' nothingCleared={kept}");
            });

            Check("Discord identity: every Discord command that acts or moves value renews its evidence before asking the one gate", () =>
            {
                string ns = "KMHServerAddon.Features.Discord.";
                var economy = new[] { ("DiscordTradeCommands", "HandleBuy"), ("DiscordTradeCommands", "HandleCancel"),
                                      ("DiscordTradeCommands", "HandleSell"), ("DiscordBuyButton", "HandleBuyClick") };
                var act = new[] { ("DiscordShowcaseCommands", "HandleShowcase"), ("DiscordWtbCommands", "HandleWtb"),
                                  ("DiscordBrowseCommands", "HandleTreasury"), ("DiscordBrowseCommands", "HandleHistory"),
                                  ("DiscordBridge", "RunCommandAsync") };
                var missing = new List<string>();
                foreach ((string t, string m) in economy)
                {
                    List<string> calls = KmhIlReader.CallsMadeBy(ns + t, m);
                    if (!calls.Contains("ConfirmForEconomyAsync") || !calls.Contains("ActiveLinkedUser")) missing.Add(t + "." + m);
                }
                foreach ((string t, string m) in act)
                    if (!KmhIlReader.CallsMadeBy(ns + t, m).Contains("ConfirmAsync")) missing.Add(t + "." + m);
                return (missing.Count == 0, missing.Count == 0 ? "" : "not re-checked: " + string.Join(", ", missing));
            });

            // ---- verified tickets, offers and consent ----

            ServerClient Session(string user, string gid)
            {
                var c = new ServerClient(null, null, createListener: false);
                c.GetData<UserFile>(new UserFile { Username = user });
                if (gid != null) KmhVerifiedPlayers.Record(c, gid, user);
                return c;
            }
            KmhJoinTicket Ticket(string gid, bool linked, int version = KmhJoinTicket.Version2)
                => new KmhJoinTicket { Version = version, PlayerGlobalId = gid, Username = "global-handle", DiscordLinked = linked };
            // Consent is asked only on a server whose Discord is on; the checks below run on one unless they say otherwise.
            discordOn = true;
            Features.Discord.DiscordBridge.SetConfigForTest(DiscordOnConfig());
            var offers = new List<(ServerClient C, object Data)>();
            var answered = new List<string>();
            KmhRouter.OutboundForTest = (cl, kind, data) =>
            {
                if (kind == KmhProtocol.Kind.DiscordGlobalOffer) offers.Add((cl, data));
                if (kind != KmhProtocol.Kind.DiscordGlobalConsentResult) return;
                var o = Newtonsoft.Json.Linq.JObject.FromObject(data);
                answered.Add($"accept={(bool?)o["accept"]} ok={(bool?)o["ok"]}");
            };
            (bool Ok, string Reply) Consent(ServerClient c, string user, bool accept)
                => DiscordIdentity.ConsentAsync(c, user, accept).GetAwaiter().GetResult();

            // Owner decision 11-25: a Discord link has no use where no bot runs, so such a server never asks.
            Check("Discord consent: a server with Discord off (disabled, or no bot configured) asks nothing, records no decline, refuses /kmh link use and does not advertise discord_links", () =>
            {
                ServerClient c = Session("selftest_alice", G1), p = Session("selftest_paul", G2);
                try
                {
                    var wrong = new List<string>();
                    var disabled = DiscordOnConfig();
                    disabled.Enabled = false;
                    foreach ((string what, Features.Discord.DiscordConfig cfg) in new[] { ("disabled", disabled), ("no bot", new Features.Discord.DiscordConfig()) })
                    {
                        Features.Discord.DiscordBridge.SetConfigForTest(cfg);
                        offers.Clear();
                        LinkedAccountsStore.ResetForTest();
                        GlobalDiscordLink paused = Verified(G2, Snowflake, 60, 60);
                        paused.SuspendedAtUnix = now;
                        LinkedAccountsStore.SetGlobalLink("selftest_paul", paused);
                        DiscordIdentity.OnVerifiedTicket(c, "selftest_alice", Ticket(G1, true), now);
                        DiscordIdentity.OnVerifiedTicket(p, "selftest_paul", Ticket(G2, true), now);
                        bool reoffered = DiscordIdentity.Reoffer(c, "selftest_alice", out string why);
                        bool advertised = Array.IndexOf(KmhCapabilities.Manifest.Split(','), KmhCapabilities.DiscordLinks) >= 0;
                        if (offers.Count != 0 || LinkedAccountsStore.GlobalLinkFor("selftest_alice") != null || reoffered || advertised)
                            wrong.Add($"{what}: offers={offers.Count} recorded={LinkedAccountsStore.GlobalLinkFor("selftest_alice")?.Consent ?? "none"} reoffered={reoffered} ({why}) advertised={advertised}");
                    }
                    Features.Discord.DiscordBridge.SetConfigForTest(DiscordOnConfig());
                    offers.Clear();
                    DiscordIdentity.OnVerifiedTicket(c, "selftest_alice", Ticket(G1, true), now);
                    DiscordIdentity.OnVerifiedTicket(p, "selftest_paul", Ticket(G2, true), now);
                    bool askedWhenOn = offers.Count == 2 && Array.IndexOf(KmhCapabilities.Manifest.Split(','), KmhCapabilities.DiscordLinks) >= 0;
                    return (wrong.Count == 0 && askedWhenOn, $"off: [{string.Join("; ", wrong)}] on: offers={offers.Count} advertised={askedWhenOn}");
                }
                finally { foreach (ServerClient s in new[] { c, p }) { KmhVerifiedPlayers.Forget(s); DiscordIdentity.Forget(s); } }
            });

            Check("Discord consent: a ticket saying a Discord is linked draws an offer naming no Discord account, and stores nothing", () =>
            {
                offers.Clear();
                ServerClient c = Session("selftest_alice", G1);
                try
                {
                    DiscordIdentity.OnVerifiedTicket(c, "selftest_alice", Ticket(G1, true), now);
                    bool empty = offers.Count == 1 && !Newtonsoft.Json.Linq.JObject.FromObject(offers[0].Data).HasValues;
                    DiscordIdentity.OnVerifiedTicket(c, "selftest_alice", Ticket(G1, false, version: 1), now);
                    bool stored = LinkedAccountsStore.GlobalLinkFor("selftest_alice") != null;
                    return (empty && !stored, $"oneEmptyOffer={empty} storedBeforeConsent={stored}");
                }
                finally { KmhVerifiedPlayers.Forget(c); DiscordIdentity.Forget(c); }
            });

            Check("Discord consent: taken only from the offered session while still verified as that player, and the id is the one Global answers", () =>
            {
                offers.Clear();
                ServerClient c = Session("selftest_alice", G1), other = Session("selftest_alice", G1);
                string asked = null;
                DiscordIdentity.LookupForTest = (g, ct) => { asked = g; return Answer(true, Snowflake + 1); };
                try
                {
                    DiscordIdentity.OnVerifiedTicket(c, "selftest_alice", Ticket(G1, true), now);
                    bool otherSession = Consent(other, "selftest_alice", true).Ok;
                    bool otherAccount = Consent(c, "selftest_mallory", true).Ok;
                    DiscordIdentity.OnVerifiedTicket(c, "selftest_alice", Ticket(G1, true), now);
                    KmhVerifiedPlayers.Record(c, G2, "selftest_alice");
                    asked = null;
                    bool reverified = Consent(c, "selftest_alice", true).Ok || asked != null;
                    KmhVerifiedPlayers.Record(c, G1, "selftest_alice");
                    // The session changes hands while Global is answering: the answer is then not used.
                    DiscordIdentity.OnVerifiedTicket(c, "selftest_alice", Ticket(G1, true), now);
                    DiscordIdentity.LookupForTest = (g, ct) => { KmhVerifiedPlayers.Record(c, G2, "selftest_alice"); return Answer(true, Snowflake + 1); };
                    bool midway = Consent(c, "selftest_alice", true).Ok || LinkedAccountsStore.GlobalLinkFor("selftest_alice") != null;
                    KmhVerifiedPlayers.Record(c, G1, "selftest_alice");
                    DiscordIdentity.LookupForTest = (g, ct) => { asked = g; return Answer(true, Snowflake + 1); };
                    DiscordIdentity.OnVerifiedTicket(c, "selftest_alice", Ticket(G1, true), now);
                    asked = null;
                    (bool right, string said) = Consent(c, "selftest_alice", true);
                    bool twice = Consent(c, "selftest_alice", true).Ok;
                    GlobalDiscordLink g = LinkedAccountsStore.GlobalLinkFor("selftest_alice");
                    bool fromGlobal = g != null && g.IsAccepted && g.Snowflake == Snowflake + 1 && g.GlobalId == G1 && asked == G1
                                   && g.AccountVerifiedAtUnix == now;
                    bool acts = DiscordIdentity.PlayerFor(Snowflake + 1, DiscordIdentity.Economy) == "selftest_alice";
                    bool ok = !otherSession && !otherAccount && !reverified && !midway && right && !twice && fromGlobal && acts;
                    return (ok, $"otherSession={otherSession} otherAccount={otherAccount} otherGlobalIdOrAskedGlobal={reverified} changedDuringLookup={midway} "
                              + $"right={right} ({said}) answeredTwice={twice} idFromLookup={fromGlobal} acts={acts}");
                }
                finally { KmhVerifiedPlayers.Forget(c); KmhVerifiedPlayers.Forget(other); DiscordIdentity.Forget(c); DiscordIdentity.Forget(other); }
            });

            Check("Discord consent: when Global has no approval, no Discord, or no answer, accepting stores nothing; declining approves nothing", () =>
            {
                ServerClient c = Session("selftest_alice", G1);
                var results = new List<string>();
                try
                {
                    var cases = new (string, Func<string, System.Threading.CancellationToken, System.Threading.Tasks.Task<DiscordIdentity.LookupAnswer>>)[]
                    {
                        ("not approved", (g, ct) => System.Threading.Tasks.Task.FromResult(new DiscordIdentity.LookupAnswer { Answered = true, NotApproved = true })),
                        ("not linked", (g, ct) => Answer(false, 0)),
                        ("unreachable", (g, ct) => System.Threading.Tasks.Task.FromResult(DiscordIdentity.LookupAnswer.Failed("unreachable"))),
                    };
                    foreach ((string what, Func<string, System.Threading.CancellationToken, System.Threading.Tasks.Task<DiscordIdentity.LookupAnswer>> lookup) in cases)
                    {
                        DiscordIdentity.ResetForTest();
                        DiscordIdentity.LookupForTest = lookup;
                        DiscordIdentity.OnVerifiedTicket(c, "selftest_alice", Ticket(G1, true), now);
                        if (Consent(c, "selftest_alice", true).Ok || LinkedAccountsStore.GlobalLinkFor("selftest_alice") != null) results.Add(what);
                    }
                    int lookups = 0;
                    DiscordIdentity.LookupForTest = (g, ct) => { lookups++; return Answer(true, Snowflake); };
                    DiscordIdentity.OnVerifiedTicket(c, "selftest_alice", Ticket(G1, true), now);
                    bool declined = Consent(c, "selftest_alice", false).Ok && lookups == 0
                                 && LinkedAccountsStore.GlobalLinkFor("selftest_alice")?.Consent == GlobalDiscordLink.Declined
                                 && DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Display) == null;
                    bool ok = results.Count == 0 && declined;
                    return (ok, $"stored anyway: [{string.Join(",", results)}]; decline asked Global nothing and stored only the refusal: {declined}");
                }
                finally { KmhVerifiedPlayers.Forget(c); DiscordIdentity.Forget(c); }
            });

            // M1 and L4: one Discord per account, and a legacy link to it never acts on its own again.
            Check("Discord consent: accepting drops a legacy link to another Discord, and adopts one to the same Discord, which then never acts on its own", () =>
            {
                ServerClient a = Session("selftest_alice", G1), b = Session("selftest_bob", G2);
                try
                {
                    LinkedAccountsStore.SetLink("selftest_alice", "a#1", Snowflake, out _);
                    DiscordIdentity.LookupForTest = (g, ct) => Answer(true, g == G1 ? Snowflake + 1 : Snowflake + 2);
                    DiscordIdentity.OnVerifiedTicket(a, "selftest_alice", Ticket(G1, true), now);
                    Consent(a, "selftest_alice", true);
                    bool replaced = !LinkedAccountsStore.IsLinked("selftest_alice") && DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Act) == null
                                 && DiscordIdentity.StateOf("selftest_alice") == DiscordIdentity.StateConfirmed;
                    // A code link made after accepting names another Discord than the verified one, so it never acts.
                    LinkedAccountsStore.SetLink("selftest_alice", "a#2", Snowflake + 4, out _);
                    replaced &= DiscordIdentity.PlayerFor(Snowflake + 4, DiscordIdentity.Act) == null
                             && DiscordIdentity.PlayerFor(Snowflake + 1, DiscordIdentity.Act) == "selftest_alice";
                    LinkedAccountsStore.SetLink("selftest_bob", "b#1", Snowflake + 2, out _);
                    DiscordIdentity.OnVerifiedTicket(b, "selftest_bob", Ticket(G2, true), now);
                    Consent(b, "selftest_bob", true);
                    bool adopted = LinkedAccountsStore.IsLinked("selftest_bob") && DiscordIdentity.StateOf("selftest_bob") == DiscordIdentity.StateAdopted;
                    GlobalDiscordLink g = LinkedAccountsStore.GlobalLinkFor("selftest_bob");
                    g.AccountVerifiedAtUnix = now - 9 * Day;
                    LinkedAccountsStore.SetGlobalLink("selftest_bob", g);
                    bool governed = DiscordIdentity.PlayerFor(Snowflake + 2, DiscordIdentity.Display) == null
                                 && DiscordIdentity.DiscordFor("selftest_bob", DiscordIdentity.Act) == 0;
                    bool ok = replaced && adopted && governed;
                    return (ok, $"differentLegacyDropped={replaced} sameLegacyAdopted={adopted} adoptedLegacyNotAloneWhenExpired={governed}");
                }
                finally { KmhVerifiedPlayers.Forget(a); KmhVerifiedPlayers.Forget(b); DiscordIdentity.Forget(a); DiscordIdentity.Forget(b); }
            });

            // L5: only the stored link's own Global player can revoke it, by ticket or by lookup.
            Check("Discord consent: a ticket without Discord revokes only when it comes from the link's own Global player, and drops a same-id legacy link only", () =>
            {
                LinkedAccountsStore.SetLink("selftest_alice", "a#1", Snowflake, out _);
                LinkedAccountsStore.SetGlobalLink("selftest_alice", Verified(G1, Snowflake, 60, 60));
                LinkedAccountsStore.SetLink("selftest_bob", "b#1", Snowflake + 2, out _);
                LinkedAccountsStore.SetGlobalLink("selftest_bob", Verified(G2, Snowflake + 3, 60, 60));
                ServerClient intruder = Session("selftest_alice", G2), a = Session("selftest_alice", G1), b = Session("selftest_bob", G2);
                try
                {
                    DiscordIdentity.OnVerifiedTicket(intruder, "selftest_alice", Ticket(G2, false), now);
                    bool untouched = LinkedAccountsStore.GlobalLinkFor("selftest_alice")?.IsAccepted == true && LinkedAccountsStore.IsLinked("selftest_alice");
                    DiscordIdentity.OnVerifiedTicket(a, "selftest_alice", Ticket(G1, false), now);
                    bool sameDropped = LinkedAccountsStore.GlobalLinkFor("selftest_alice") == null && !LinkedAccountsStore.IsLinked("selftest_alice");
                    DiscordIdentity.OnVerifiedTicket(b, "selftest_bob", Ticket(G2, false), now);
                    bool otherKept = LinkedAccountsStore.GlobalLinkFor("selftest_bob") == null && LinkedAccountsStore.DiscordIdFor("selftest_bob") == Snowflake + 2
                                  && DiscordIdentity.PlayerFor(Snowflake + 2, DiscordIdentity.Act) == "selftest_bob";
                    bool ok = untouched && sameDropped && otherKept;
                    return (ok, $"anotherPlayerCouldNotRevoke={untouched} sameIdLegacyDropped={sameDropped} otherIdLegacyKept={otherKept}");
                }
                finally { foreach (ServerClient s in new[] { intruder, a, b }) { KmhVerifiedPlayers.Forget(s); DiscordIdentity.Forget(s); } }
            });

            // N3: a lookup can only pause a link; only the same player's ticket without Discord deletes anything.
            Check("Discord identity: a lookup saying unlinked, not approved, or another Discord pauses the link, keeps it and its adopted legacy link, and nothing acts", () =>
            {
                var wrong = new List<string>();
                foreach ((string what, DiscordIdentity.LookupAnswer answer) in new[]
                {
                    ("unlinked", new DiscordIdentity.LookupAnswer { Answered = true, Linked = false }),
                    ("not approved", new DiscordIdentity.LookupAnswer { Answered = true, NotApproved = true }),
                    ("another id", new DiscordIdentity.LookupAnswer { Answered = true, Linked = true, DiscordId = Snowflake + 9 }),
                })
                {
                    LinkedAccountsStore.ResetForTest();
                    DiscordIdentity.ResetForTest();
                    LinkedAccountsStore.SetLink("selftest_alice", "a#1", Snowflake, out _);
                    LinkedAccountsStore.SetGlobalLink("selftest_alice", Verified(G1, Snowflake, Hour, 2 * Hour));
                    DiscordIdentity.LookupForTest = (g, ct) => System.Threading.Tasks.Task.FromResult(answer);
                    DiscordIdentity.ConfirmForEconomyAsync(Snowflake).GetAwaiter().GetResult();
                    GlobalDiscordLink g = LinkedAccountsStore.GlobalLinkFor("selftest_alice");
                    bool kept = g != null && g.IsAccepted && g.IsSuspended && g.Snowflake == Snowflake && LinkedAccountsStore.DiscordIdFor("selftest_alice") == Snowflake;
                    bool refused = DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Display, out string why) == null && why == DiscordIdentity.Suspended
                                && DiscordIdentity.DiscordFor("selftest_alice", DiscordIdentity.Display) == 0
                                && DiscordIdentity.StateOf("selftest_alice") == DiscordIdentity.StateSuspended;
                    int asked = 0;
                    DiscordIdentity.LookupForTest = (gid, ct) => { asked++; return Answer(true, Snowflake); };
                    DiscordIdentity.ConfirmForEconomyAsync(Snowflake).GetAwaiter().GetResult();
                    if (!kept || !refused || asked != 0) wrong.Add($"{what}(kept={kept} refused={refused} askedAgain={asked})");
                }
                ServerClient a = Session("selftest_alice", G1);
                try
                {
                    offers.Clear();
                    DiscordIdentity.OnVerifiedTicket(a, "selftest_alice", Ticket(G1, true), now);
                    bool reasked = offers.Count == 1;
                    bool resumed = Consent(a, "selftest_alice", true).Ok && LinkedAccountsStore.GlobalLinkFor("selftest_alice")?.IsSuspended == false
                                && DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Act) == "selftest_alice" && LinkedAccountsStore.IsLinked("selftest_alice");
                    LinkedAccountsStore.SuspendGlobalLink("selftest_alice", G1, Snowflake, now);
                    DiscordIdentity.OnVerifiedTicket(a, "selftest_alice", Ticket(G1, false), now);
                    bool removed = LinkedAccountsStore.GlobalLinkFor("selftest_alice") == null && !LinkedAccountsStore.IsLinked("selftest_alice");
                    bool ok = wrong.Count == 0 && reasked && resumed && removed;
                    return (ok, $"wrong: [{string.Join(",", wrong)}]; askedAgainOnJoin={reasked} resumedByAccepting={resumed} removedOnlyByTicketWithoutDiscord={removed}");
                }
                finally { KmhVerifiedPlayers.Forget(a); DiscordIdentity.Forget(a); }
            });

            // N1b: one Discord, one account, whichever side holds it; the refusal says which.
            Check("Discord consent and link codes: a Discord another account holds by code or by verified link is refused both ways, naming the holder and how", () =>
            {
                ServerClient a = Session("selftest_alice", G1);
                try
                {
                    LinkedAccountsStore.SetLink("selftest_bob", "b#1", Snowflake, out _);
                    DiscordIdentity.LookupForTest = (g, ct) => Answer(true, Snowflake);
                    DiscordIdentity.OnVerifiedTicket(a, "selftest_alice", Ticket(G1, true), now);
                    (bool byCode, string codeWhy) = Consent(a, "selftest_alice", true);
                    bool codeRefused = !byCode && LinkedAccountsStore.GlobalLinkFor("selftest_alice") == null
                                    && codeWhy.Contains("'selftest_bob'") && codeWhy.Contains("link code");
                    LinkedAccountsStore.ResetForTest();
                    GlobalDiscordLink carol = Verified(G2, Snowflake + 1, 60, 60);
                    carol.SuspendedAtUnix = now;
                    LinkedAccountsStore.SetGlobalLink("selftest_carol", carol);
                    bool linked = LinkedAccountsStore.SetLink("selftest_dave", "d#1", Snowflake + 1, out string verifiedWhy);
                    Features.Discord.DiscordLinkFlow.Redeem(Features.Discord.DiscordLinkFlow.IssueCodeFor("selftest_dave"), "d#1", "dave", Snowflake + 1, out _);
                    bool confirmed = Features.Discord.DiscordBridge.ConfirmLink("selftest_dave", out string reply);
                    bool verifiedRefused = !linked && !confirmed && !LinkedAccountsStore.IsLinked("selftest_dave")
                                        && verifiedWhy.Contains("'selftest_carol'") && verifiedWhy.Contains("Colony Nexus Global link") && reply.Contains("'selftest_carol'");
                    bool logged = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.LinkedAccounts.DiscordIdentity", "ConsentAsync").Contains("Warn")
                               && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordBridge", "ConfirmLink").Contains("Warn");
                    bool ok = codeRefused && verifiedRefused && logged;
                    return (ok, $"consentWhileCodeLinkElsewhere={byCode} ({codeWhy}); codeWhileVerifiedElsewhere linked={linked} confirmed={confirmed} ({verifiedWhy} | {reply}); logged={logged}");
                }
                finally { KmhVerifiedPlayers.Forget(a); DiscordIdentity.Forget(a); }
            });

            Check("Discord consent: the client is told whether its accept was taken, so a refusal can withdraw the approval it gave", () =>
            {
                ServerClient a = Session("selftest_alice", G1);
                try
                {
                    answered.Clear();
                    DiscordIdentity.LookupForTest = (g, ct) => System.Threading.Tasks.Task.FromResult(new DiscordIdentity.LookupAnswer { Answered = true, NotApproved = true });
                    DiscordIdentity.OnVerifiedTicket(a, "selftest_alice", Ticket(G1, true), now);
                    DiscordIdentity.AnswerConsentAsync(a, "selftest_alice", true).GetAwaiter().GetResult();
                    DiscordIdentity.LookupForTest = (g, ct) => Answer(true, Snowflake);
                    DiscordIdentity.OnVerifiedTicket(a, "selftest_alice", Ticket(G1, true), now);
                    DiscordIdentity.AnswerConsentAsync(a, "selftest_alice", true).GetAwaiter().GetResult();
                    string said = string.Join(" | ", answered);
                    bool ok = said == "accept=True ok=False | accept=True ok=True";
                    return (ok, said);
                }
                finally { KmhVerifiedPlayers.Forget(a); DiscordIdentity.Forget(a); }
            });

            Check("Discord identity: Global's own 404 is 'not approved'; a bare 404 or an outage is no answer", () =>
            {
                bool own = DiscordIdentity.IsNotApproved(new GlobalCallResult { Ok = false, Status = 404, ErrorCode = "KMH-DSC-777" });
                bool bare = DiscordIdentity.IsNotApproved(new GlobalCallResult { Ok = false, Status = 404, ErrorCode = "" });
                bool other = DiscordIdentity.IsNotApproved(new GlobalCallResult { Ok = false, Status = 503, ErrorCode = "KMH-DSC-770" });
                bool ok = own && !bare && !other;
                return (ok, $"globalRefusal={own} bareNotFound={bare} outage={other}");
            });

            // The holder is the same Colony Nexus player's other account: Global's answer does not make it stale (A5 below).
            Check("Discord consent: a v1 ticket changes nothing; a declined link is not asked again on the next join; /kmh link use asks; a Discord another account of the same player uses is refused", () =>
            {
                offers.Clear();
                LinkedAccountsStore.SetGlobalLink("selftest_alice", Verified(G2, Snowflake, 60, 60));
                ServerClient c = Session("selftest_alice", G2), d = Session("selftest_dave", G2);
                try
                {
                    DiscordIdentity.OnVerifiedTicket(c, "selftest_alice", Ticket(G2, false, version: 1), now);
                    bool keptByV1 = LinkedAccountsStore.GlobalLinkFor("selftest_alice")?.IsAccepted == true;
                    DiscordIdentity.OnVerifiedTicket(d, "selftest_dave", Ticket(G2, true), now);
                    Consent(d, "selftest_dave", false);
                    int afterDecline = offers.Count;
                    DiscordIdentity.OnVerifiedTicket(d, "selftest_dave", Ticket(G2, true), now);
                    bool notReasked = offers.Count == afterDecline;
                    bool reoffered = DiscordIdentity.Reoffer(d, "selftest_dave", out _) && offers.Count == afterDecline + 1;
                    DiscordIdentity.LookupForTest = (g, ct) => Answer(true, Snowflake);
                    (bool taken, string why) = Consent(d, "selftest_dave", true);
                    bool ok = keptByV1 && afterDecline == 1 && notReasked && reoffered && !taken && why.Contains("selftest_alice");
                    return (ok, $"keptByV1={keptByV1} offers={afterDecline} notAskedAgain={notReasked} reoffered={reoffered} acceptedWhileAliceUsesIt={taken} ({why})");
                }
                finally { foreach (ServerClient s in new[] { c, d }) { KmhVerifiedPlayers.Forget(s); DiscordIdentity.Forget(s); } }
            });

            // A5: Global holds one player per Discord account, so its answer for another player makes the older link stale.
            Check("Discord consent: Global confirming the Discord for another player pauses the older player's link and its governed legacy link instead of blocking; a failed write changes nothing", () =>
            {
                ServerClient d = Session("selftest_dave", G2);
                try
                {
                    LinkedAccountsStore.SetLink("selftest_alice", "a#1", Snowflake, out _);
                    LinkedAccountsStore.SetGlobalLink("selftest_alice", Verified(G1, Snowflake, 60, 60));
                    DiscordIdentity.LookupForTest = (g, ct) => Answer(true, Snowflake);

                    DiscordIdentity.OnVerifiedTicket(d, "selftest_dave", Ticket(G2, true), now);
                    bool failedWrite;
                    using (JsonFileStore.FailWritesForTest(_ => "injected: disk full"))
                        failedWrite = !Consent(d, "selftest_dave", true).Ok;
                    JsonFileStore.ClearFailureStateForTest();
                    bool rolledBack = failedWrite && LinkedAccountsStore.GlobalLinkFor("selftest_alice")?.IsSuspended == false
                                   && LinkedAccountsStore.GlobalLinkFor("selftest_dave")?.IsAccepted != true;

                    DiscordIdentity.OnVerifiedTicket(d, "selftest_dave", Ticket(G2, true), now);
                    (bool taken, string why) = Consent(d, "selftest_dave", true);
                    GlobalDiscordLink alice = LinkedAccountsStore.GlobalLinkFor("selftest_alice");
                    bool paused = taken && alice != null && alice.IsAccepted && alice.IsSuspended && LinkedAccountsStore.DiscordIdFor("selftest_alice") == Snowflake;
                    bool daveActs = DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Display) == "selftest_dave"
                                 && DiscordIdentity.DiscordFor("selftest_alice", DiscordIdentity.Display) == 0
                                 && DiscordIdentity.StateOf("selftest_alice") == DiscordIdentity.StateSuspended;

                    LinkedAccountsStore.ResetForTest();
                    LinkedAccountsStore.SetLink("selftest_bob", "b#1", Snowflake, out _);
                    DiscordIdentity.OnVerifiedTicket(d, "selftest_dave", Ticket(G2, true), now);
                    (bool overCode, string codeWhy) = Consent(d, "selftest_dave", true);
                    bool codeStillRefuses = !overCode && codeWhy.Contains("'selftest_bob'") && codeWhy.Contains("kmh unlink-player selftest_bob");

                    bool ok = rolledBack && paused && daveActs && codeStillRefuses;
                    return (ok, $"failedWriteRolledBack={rolledBack} accepted={taken} ({why}) olderPausedKept={paused} newPlayerActs={daveActs} "
                              + $"legacyHolderStillRefuses={codeStillRefuses} ({codeWhy})");
                }
                finally { KmhVerifiedPlayers.Forget(d); DiscordIdentity.Forget(d); }
            });

            // A4: the ban follows the Discord account, so pausing or revoking a link does not let a banned player's Discord back in.
            Check("Discord chat: a ban covers every account naming the Discord id, a paused link included, and a banned account's link cannot be removed from Discord", () =>
            {
                List<Features.Moderation.BanEntry> bans = Features.Moderation.BanStore.SnapshotForTest();
                try
                {
                    Features.Moderation.BanStore.ResetForTest();
                    Features.Moderation.BanStore.Add(new Features.Moderation.BanEntry { Username = "selftest_banned", Reason = "selftest", AtUnix = now }, out _);
                    GlobalDiscordLink paused = Verified(G1, Snowflake, 60, 60);
                    paused.SuspendedAtUnix = now;
                    LinkedAccountsStore.SetGlobalLink("selftest_banned", paused);
                    bool pausedBlocked = DiscordIdentity.PlayerFor(Snowflake, DiscordIdentity.Display) == null
                                      && !Features.Discord.DiscordBridge.RelaysFrom(Snowflake);
                    LinkedAccountsStore.ResetForTest();
                    LinkedAccountsStore.SetLink("selftest_banned", "x#1", Snowflake + 2, out _);
                    LinkedAccountsStore.SetGlobalLink("selftest_banned", Verified(G1, Snowflake + 2, 60, 60));
                    bool governedBlocked = !Features.Discord.DiscordBridge.RelaysFrom(Snowflake + 2);
                    LinkedAccountsStore.SetLink("selftest_alice", "a#1", Snowflake + 3, out _);
                    bool othersRelay = Features.Discord.DiscordBridge.RelaysFrom(Snowflake + 3) && Features.Discord.DiscordBridge.RelaysFrom(Snowflake + 4);
                    // Another account now verified for the same Discord acts as nobody while the banned one still names it.
                    LinkedAccountsStore.SuspendGlobalLink("selftest_banned", G1, Snowflake + 2, now);
                    LinkedAccountsStore.SetGlobalLink("selftest_dave", Verified(G2, Snowflake + 2, 60, 60));
                    string actor = Features.Discord.DiscordCommandUtil.ActiveLinkedUser(Snowflake + 2, DiscordIdentity.Display, "here", out string refusal);
                    string clean = Features.Discord.DiscordCommandUtil.ActiveLinkedUser(Snowflake + 3, DiscordIdentity.Display, "here", out string none);
                    bool actRefused = actor == null && (refusal ?? "").Contains("banned") && clean == "selftest_alice" && none == null;
                    bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.KmhChatDiscordBridge", "Ingest").Contains("AnyLinkedAccountBanned")
                              && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordBridge", "HandleUnlink").Contains("IsBannedAccount");
                    bool ok = pausedBlocked && governedBlocked && othersRelay && actRefused && wired;
                    return (ok, $"pausedLinkBlocked={pausedBlocked} governedLinkBlocked={governedBlocked} othersRelay={othersRelay} "
                              + $"actingRefused={actRefused} ({actor ?? "nobody"}: {refusal}) chatAndUnlinkAsk={wired}");
                }
                finally { Features.Moderation.BanStore.RestoreForTest(bans); }
            });

            Check("Discord consent: the account comes from the RWT session, never from the ticket's name", () =>
            {
                offers.Clear();
                ServerClient c = Session("selftest_mallory", G1);
                try
                {
                    KmhJoinTicket t = Ticket(G1, true);
                    t.Username = "selftest_alice";
                    DiscordIdentity.OnVerifiedTicket(c, c.GetData<UserFile>().Username, t, now);
                    DiscordIdentity.LookupForTest = (g, ct) => Answer(true, Snowflake);
                    Consent(c, "selftest_mallory", true);
                    bool ok = LinkedAccountsStore.GlobalLinkFor("selftest_alice") == null && LinkedAccountsStore.GlobalLinkFor("selftest_mallory") != null
                           && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Global.KmhJoinTicketHandler", "Handle").Contains("OnVerifiedTicket");
                    return (ok, ok ? "only the session's own account was touched" : "THE TICKET'S NAME CHOSE THE ACCOUNT");
                }
                finally { KmhVerifiedPlayers.Forget(c); DiscordIdentity.Forget(c); }
            });

            // L3: role sync and extensions read the resolver's act answer, so a link that may not act grants nothing there.
            Check("Discord identity: guild role sync and the extension SDK follow the resolver, and the SDK's economy call re-checks first", () =>
            {
                LinkedAccountsStore.SetLink("selftest_alice", "a#1", Snowflake, out _);
                LinkedAccountsStore.SetLink("selftest_bob", "b#1", Snowflake + 2, out _);
                LinkedAccountsStore.SetGlobalLink("selftest_bob", Verified(G2, Snowflake + 2, 9 * Day, 60));
                var sdk = new Extensibility.LinkedAccountsApiImpl();
                bool legacyCurrent = Features.Discord.DiscordGuildRoleSync.IsCurrent("selftest_alice", Snowflake);
                bool expiredCurrent = Features.Discord.DiscordGuildRoleSync.IsCurrent("selftest_bob", Snowflake + 2);
                bool sdkLegacy = sdk.IsLinked("selftest_alice") && sdk.DiscordIdFor("selftest_alice") == Snowflake && sdk.UsernameByDiscordId(Snowflake) == "selftest_alice";
                bool sdkExpired = !sdk.IsLinked("selftest_bob") && sdk.DiscordIdFor("selftest_bob") == 0 && sdk.UsernameByDiscordId(Snowflake + 2) == null;
                LinkedAccountsStore.SetGlobalLink("selftest_bob", Verified(G2, Snowflake + 2, Hour, 2 * Hour));
                DiscordIdentity.LookupForTest = (g, ct) => Answer(true, Snowflake + 2);
                string economy = sdk.ConfirmForEconomyAsync(Snowflake + 2).GetAwaiter().GetResult();
                bool candidates = Features.Discord.DiscordGuildRoleSync.Candidates().Exists(kv => kv.Key == "selftest_bob" && kv.Value == Snowflake + 2);
                bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordGuildRoleSync", "ReconcileUser").Contains("IsCurrent")
                          && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordGuildRoleSync", "ReconcileUser").Contains("ConfirmAsync");
                bool ok = legacyCurrent && !expiredCurrent && sdkLegacy && sdkExpired && economy == "selftest_bob" && candidates && wired;
                return (ok, $"roleSync legacy={legacyCurrent} expired={expiredCurrent}; sdk legacy={sdkLegacy} expiredHidden={sdkExpired} "
                          + $"economyAfterRecheck='{economy}' candidates={candidates} reconcileAsks={wired}");
            });

            Check("Discord identity: a lookup answer naming another player, or linked without an id, confirms nobody", () =>
            {
                var other = DiscordIdentity.ReadAnswer(Newtonsoft.Json.Linq.JObject.Parse($"{{\"player_global_id\":\"{G2}\",\"linked\":true,\"discord_id\":\"{Snowflake}\"}}"), G1);
                var noId = DiscordIdentity.ReadAnswer(Newtonsoft.Json.Linq.JObject.Parse($"{{\"player_global_id\":\"{G1}\",\"linked\":true}}"), G1);
                var good = DiscordIdentity.ReadAnswer(Newtonsoft.Json.Linq.JObject.Parse($"{{\"player_global_id\":\"{G1}\",\"linked\":true,\"discord_id\":\"{Snowflake}\"}}"), G1);
                bool ok = !other.Answered && !noId.Answered && good.Answered && good.Linked && good.DiscordId == Snowflake;
                return (ok, $"other={other.Answered} noId={noId.Answered} good={good.Answered}/{good.DiscordId}");
            });

            // Secrets reach a log only through an interpolation, so every log call in the new paths is read for one.
            Check("Discord identity: no log line in the link, lookup or health paths interpolates a token, signature or bearer", () =>
            {
                var bad = new List<string>();
                foreach (string file in new[] { "Features/LinkedAccounts/DiscordIdentity.cs", "Features/LinkedAccounts/LinkedAccountsStore.cs",
                                                "Features/Discord/Core/DiscordHealth.cs", "Features/Discord/Core/DiscordConfig.cs" })
                {
                    string src = KmhSourceProbe.Read(file);
                    if (src == null) return (false, Diagnostics.KmhSelfTestResult.SkipPrefix + "no source tree beside this build");
                    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                                 KmhSourceProbe.Code(src), @"ServerLog\.\w+\((?:[^;]|;(?!\s*$))*?\);", System.Text.RegularExpressions.RegexOptions.Multiline))
                        if (System.Text.RegularExpressions.Regex.IsMatch(m.Value, @"\{[^}]*(Signature|Token|token|Bearer|bearer|Secret|secret)[^}]*\}")) bad.Add(file + ": " + m.Value);
                }
                return (bad.Count == 0, bad.Count == 0 ? "" : string.Join(" | ", bad));
            });

            Check("Linked accounts: a v1 LinkedAccounts.json is copied aside before its v2 rewrite, keeps every link, and a second load changes nothing", () =>
            {
                string path = KmhDataPaths.LinkedAccountsFile;
                string dir = System.IO.Path.GetDirectoryName(path);
                var made = new List<string>();
                string v1 = "{\n  \"Links\": { \"selftest_v1\": \"old#1\" },\n  \"DiscordIds\": { \"selftest_v1\": " + Snowflake + " }\n}";
                try
                {
                    System.IO.Directory.CreateDirectory(dir);
                    var already = new HashSet<string>(System.IO.Directory.GetFiles(dir, LinkedAccountsStore.BackupPrefix + "*"));
                    System.IO.File.WriteAllText(path, v1);
                    using (JsonFileStore.FailWritesForTest(p => p.IndexOf(LinkedAccountsStore.BackupPrefix, StringComparison.Ordinal) >= 0 ? "injected: disk full" : null))
                        LinkedAccountsStore.LoadFromDisk();
                    bool untouched = System.IO.File.ReadAllText(path) == v1;
                    JsonFileStore.ClearFailureStateForTest();
                    LinkedAccountsStore.ResetForTest();
                    LinkedAccountsStore.LoadFromDisk();
                    foreach (string f in System.IO.Directory.GetFiles(dir, LinkedAccountsStore.BackupPrefix + "*")) if (!already.Contains(f)) made.Add(f);
                    bool backedUp = made.Count == 1 && System.IO.File.ReadAllText(made[0]) == v1;
                    var after = Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(path));
                    bool upgraded = (int?)after["SchemaVersion"] == LinkedAccountsStore.CurrentSchema && after["GlobalLinks"] != null;
                    bool kept = LinkedAccountsStore.DiscordIdFor("selftest_v1") == Snowflake;
                    LinkedAccountsStore.ResetForTest();
                    LinkedAccountsStore.LoadFromDisk();
                    int count = 0;
                    foreach (string f in System.IO.Directory.GetFiles(dir, LinkedAccountsStore.BackupPrefix + "*")) if (!already.Contains(f)) count++;
                    bool idempotent = count == 1 && LinkedAccountsStore.DiscordIdFor("selftest_v1") == Snowflake;
                    bool ok = untouched && backedUp && upgraded && kept && idempotent;
                    return (ok, $"left alone without a backup={untouched} backedUp={backedUp} upgraded={upgraded} linksKept={kept} secondLoadNoop={idempotent}");
                }
                finally { foreach (string f in made) try { System.IO.File.Delete(f); } catch { } }
            });
        }
    }
}
