using System;
using System.Collections.Generic;
using KMHServerAddon.Features.Chat;
using KMHServerAddon.Features.Chat.Dto;
using KMHServerAddon.Features.Discord;

namespace KMHServerAddon.Maintenance
{
    // Live send and broadcast are deliberately not exercised, because they would add messages other players see.
    internal static class KmhChatSelfTest
    {
        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();

            string clamped = ChatStore.Normalize(new string('x', ChatStore.MaxMessageLength + 40));
            r.Add(("Chat: overlong message clamped", clamped.Length == ChatStore.MaxMessageLength, $"{clamped.Length}/{ChatStore.MaxMessageLength}"));

            string norm = ChatStore.Normalize("a\tb\nc");
            r.Add(("Chat: control stripped, \\n kept", norm == "ab\nc", $"'{norm}'"));

            r.Add(("Chat: blank normalizes to empty", ChatStore.Normalize("   ") == "", ""));

            string dmLogged = ChatChannels.Dm("amy", "bob");
            string dmLine = ChatHandler.LogLine(dmLogged, "amy", "meet at the north gate");
            string pubLine = ChatHandler.LogLine(ChatChannels.Server, "amy", "hello all");
            r.Add(("Chat: a DM's words never reach the server log; public chat still does",
                   !string.IsNullOrEmpty(dmLogged) && !dmLine.Contains("north gate") && dmLine.Contains("amy")
                   && pubLine.Contains("hello all"), $"'{dmLine}' / '{pubLine}'"));

            long now = DateTime.UtcNow.Ticks;
            var ring = new List<ChatMessage>();
            for (int i = 0; i < ChatStore.MaxRecentPerChannel + 50; i++) ring.Add(new ChatMessage { Id = i + 1, SentUtcTicks = now });
            ChatStore.TrimRing(ring, now);
            r.Add(("Chat: ring bounded by count", ring.Count == ChatStore.MaxRecentPerChannel, $"{ring.Count}/{ChatStore.MaxRecentPerChannel}"));

            long old = now - TimeSpan.FromHours(ChatStore.RetentionHours + 1).Ticks;
            var aged = new List<ChatMessage> { new ChatMessage { Id = 1, SentUtcTicks = old }, new ChatMessage { Id = 2, SentUtcTicks = now } };
            ChatStore.TrimRing(aged, now);
            r.Add(("Chat: stale line dropped by age", aged.Count == 1 && aged[0].Id == 2, $"count={aged.Count}"));

            // Balances are int while caps and off-map value are long, so a large enough credit could wrap to a debt.
            int nearMax = int.MaxValue - 10;
            r.Add(("Treasury: a credit past int.MaxValue saturates, never wraps",
                   Util.KmhSafe.AddSaturating(nearMax, 1000, out bool cl1) == int.MaxValue && cl1, ""));
            r.Add(("Treasury: merging two large vaults cannot go negative",
                   Util.KmhSafe.AddSaturating(int.MaxValue - 1, int.MaxValue - 1, out _) > 0, ""));
            r.Add(("Treasury: an ordinary credit is exact and unflagged",
                   Util.KmhSafe.AddSaturating(1000, 234, out bool cl2) == 1234 && !cl2, ""));
            r.Add(("Treasury: a debit past int.MinValue saturates",
                   Util.KmhSafe.AddSaturating(int.MinValue + 5, -100, out _) == int.MinValue, ""));

            // Mail ids come straight from the request, so these two predicates are the whole defence for attached value.
            var toBob = new Features.Mail.Dto.MailMessage { FromUsername = "amy", ToUsername = "bob" };
            r.Add(("Mail: only the recipient may claim/decline/read/delete",
                   Features.Mail.MailStore.MayReceive(toBob, "bob")
                   && Features.Mail.MailStore.MayReceive(toBob, "BOB")
                   && !Features.Mail.MailStore.MayReceive(toBob, "amy")
                   && !Features.Mail.MailStore.MayReceive(toBob, "carl"), ""));
            r.Add(("Mail: only the sender may recall",
                   Features.Mail.MailStore.MayRecall(toBob, "amy")
                   && !Features.Mail.MailStore.MayRecall(toBob, "bob")
                   && !Features.Mail.MailStore.MayRecall(toBob, "carl"), ""));
            r.Add(("Mail: a null message or blank caller is never authorised",
                   !Features.Mail.MailStore.MayReceive(null, "bob")
                   && !Features.Mail.MailStore.MayReceive(toBob, "")
                   && !Features.Mail.MailStore.MayRecall(null, "amy")
                   && !Features.Mail.MailStore.MayRecall(toBob, null), ""));

            bool dmSym = ChatChannels.Dm("Bob", "amy") == ChatChannels.Dm("amy", "BOB");
            r.Add(("Chat: DM channel is direction-independent", dmSym, ChatChannels.Dm("Bob", "amy")));

            bool wf = ChatChannels.IsWellFormed(ChatChannels.Server)
                   && ChatChannels.IsWellFormed(ChatChannels.Guild("Wolves"))
                   && ChatChannels.IsWellFormed(ChatChannels.Dm("a", "b"))
                   && !ChatChannels.IsWellFormed("bogus") && !ChatChannels.IsWellFormed("guild:") && !ChatChannels.IsWellFormed("dm:solo");
            r.Add(("Chat: channel well-formedness", wf, ""));

            bool parse = ChatChannels.TryParseGuild(ChatChannels.Guild("Wolves"), out string gn) && gn == "Wolves"
                      && ChatChannels.TryParseDm(ChatChannels.Dm("a", "b"), out _, out _);
            r.Add(("Chat: guild/DM channel parse", parse, gn));

            // A '|' inside a username can build an id the parser rejects, or make two different pairs share one room.
            r.Add(("Chat: a DM id always parses back, or is refused",
                   string.IsNullOrEmpty(ChatChannels.Dm("user|weird", "bob"))
                   || ChatChannels.TryParseDm(ChatChannels.Dm("user|weird", "bob"), out _, out _),
                   ChatChannels.Dm("user|weird", "bob")));
            r.Add(("Chat: distinct pairs cannot share a DM id",
                   string.IsNullOrEmpty(ChatChannels.Dm("a", "b|c"))
                   || ChatChannels.Dm("a", "b|c") != ChatChannels.Dm("a|b", "c"),
                   ChatChannels.Dm("a", "b|c") + " vs " + ChatChannels.Dm("a|b", "c")));

            string dm = ChatChannels.Dm("amy", "bob");
            bool part = ChatChannels.IsDmParticipant("AMY", dm) && ChatChannels.IsDmParticipant("bob", dm) && !ChatChannels.IsDmParticipant("carl", dm);
            r.Add(("Chat: DM participant check", part, ""));

            string me = "selftest-chat-" + Guid.NewGuid().ToString("N").Substring(0, 6), pal = me + "-pal", nobody = me + "-nobody";
            string guildName = "selftest chat " + Guid.NewGuid().ToString("N").Substring(0, 6);
            try
            {
                Features.PlayerStats.PlayerStatsStore.EnsurePlayer(me);
                Features.PlayerStats.PlayerStatsStore.EnsurePlayer(pal);
                bool dmOk      = ChatHandler.Canonical(me, "dm:" + pal.ToUpperInvariant() + "|" + me) == ChatChannels.Dm(me, pal);
                bool stranger  = ChatHandler.Canonical(me, ChatChannels.Dm(me, nobody)) == null;
                bool overlong  = ChatHandler.Canonical(me, "dm:" + me + "|" + new string('x', ChatChannels.MaxNamePart + 1)) == null
                              && !ChatChannels.IsWellFormed("guild:" + new string('x', ChatChannels.MaxNamePart + 1));
                bool notMember = ChatHandler.Canonical(me, "guild:" + guildName) == null;
                bool joined    = Features.Guilds.GuildStore.CreateGuildAndJoinAsAdmin(me, guildName, out string gwhy);
                string stored  = Features.Guilds.GuildStore.CurrentGuildOf(me) ?? "";
                bool guildOk   = joined && stored != guildName.ToUpperInvariant()
                              && ChatHandler.Canonical(me, "guild:" + guildName.ToUpperInvariant()) == ChatChannels.Guild(stored);
                r.Add(("Chat: a channel is rebuilt from the server's records, never the client's spelling or an invented partner",
                       dmOk && stranger && overlong && notMember && guildOk,
                       $"dm={dmOk} stranger={stranger} overlong={overlong} notMember={notMember} guild={guildOk}{(joined ? "" : " (" + gwhy + ")")}"));

                bool refusesStranger = !ChatModerationStore.SetBlock(me, nobody, true, out string strangerWhy) && strangerWhy != null;
                bool blocksPlayer    = ChatModerationStore.SetBlock(me, pal, true, out _) && ChatModerationStore.IsBlocked(me, pal);
                bool unblocks        = ChatModerationStore.SetBlock(me, pal, false, out _) && !ChatModerationStore.IsBlocked(me, pal);
                r.Add(("Chat: only a player this server knows can be blocked, and an unblock always goes through",
                       refusesStranger && blocksPlayer && unblocks, $"stranger={refusesStranger} player={blocksPlayer} unblock={unblocks}"));

                // A season reset empties the standings; the RWT account is what says the player still exists.
                string unseen = me + "-unseen";
                try
                {
                    Features.Identity.StaffRegistry.AccountsForTest(new Dictionary<string, Features.Identity.StaffRegistry.RwtAccount>(StringComparer.Ordinal)
                    { [unseen.ToUpperInvariant()] = new Features.Identity.StaffRegistry.RwtAccount(false, false) });
                    bool notInStandings = !Features.PlayerStats.PlayerStatsStore.HasPlayer(unseen);
                    bool dmUnseen    = ChatHandler.Canonical(me, ChatChannels.Dm(me, unseen)) == ChatChannels.Dm(me, unseen);
                    bool blockUnseen = ChatModerationStore.SetBlock(me, unseen, true, out string unseenWhy) && ChatModerationStore.IsBlocked(me, unseen);
                    bool stillNobody = ChatHandler.Canonical(me, ChatChannels.Dm(me, nobody)) == null && !ChatModerationStore.SetBlock(me, nobody, true, out _);
                    bool discordCannotWear = KmhChatDiscordBridge.NameTaken(unseen) && !KmhChatDiscordBridge.NameTaken(nobody);
                    r.Add(("Chat: a player with an account but not seen since a season reset can still be messaged and blocked, and no Discord name passes for them",
                           notInStandings && dmUnseen && blockUnseen && stillNobody && discordCannotWear,
                           $"absentFromStandings={notInStandings} dm={dmUnseen} block={blockUnseen} ({unseenWhy ?? "ok"}) unknownStillRefused={stillNobody}"));
                }
                finally
                {
                    Features.Identity.StaffRegistry.AccountsForTest(null);
                    ChatModerationStore.SetBlock(me, unseen, false, out _);
                }

                // An unlinked Discord member has no account; the name their bridged line showed is what gets blocked.
                string fromDiscord = me + "-dc (Discord)", linkedGhost = me + "-ghost";
                ChatMessage dcLine = ChatStore.PostForTest(fromDiscord, ChatChannels.Server, "selftest discord line", "discord", senderVerified: false);
                ChatMessage ghostLine = ChatStore.PostForTest(linkedGhost, ChatChannels.Server, "selftest linked line", "discord", senderVerified: true);
                string animRef = ChatDiscordMedia.MakeRef(111000000000000001, 222000000000000002, 333000000000000003);
                ChatMessage animLine = ChatStore.Post(me + "-dc2 (Discord)", ChatChannels.Server, "(image)", null, "discord", out _, false,
                    "https://cdn.discordapp.com/attachments/111000000000000001/333000000000000003/anim.webp?ex=1&is=2&hm=3", animRef);
                try
                {
                    bool refFound = animLine != null && animLine.MediaId.Length > 0
                                    && ChatStore.MediaRefOfMediaId(animLine.MediaId, out string animChannel) == animRef && animChannel == ChatChannels.Server
                                    && ChatStore.MediaRefOfMediaId("selftest-no-such-id", out _) == "";
                    r.Add(("Chat: a converted Discord image's message is found by its media id, so an expired link can be re-signed", refFound,
                           animLine == null ? "not posted" : $"media id '{animLine.MediaId}'"));
                    bool blocksDiscord = dcLine != null && ChatModerationStore.SetBlock(me, fromDiscord, true, out _) && ChatModerationStore.IsBlocked(me, fromDiscord);
                    bool ghostRefused = ghostLine != null && !ChatModerationStore.SetBlock(me, linkedGhost, true, out _);
                    r.Add(("Chat: an unlinked Discord member on a recent bridged line can be blocked; an unknown name still cannot",
                           blocksDiscord && ghostRefused, $"discord name={blocksDiscord} unknown verified name refused={ghostRefused}"));
                }
                finally
                {
                    ChatModerationStore.SetBlock(me, fromDiscord, false, out _);
                    if (dcLine != null) ChatStore.Remove(ChatChannels.Server, dcLine.Id);
                    if (ghostLine != null) ChatStore.Remove(ChatChannels.Server, ghostLine.Id);
                    if (animLine != null) ChatStore.Remove(ChatChannels.Server, animLine.Id);
                }

                // Owner switch off: nothing enforced, nothing deleted, unblocking still works, switching back restores.
                ChatConfig cfgB = ChatConfig.Current;
                bool wasOn = cfgB.Blocking.Enabled;
                var heard = new List<string>();
                SubProtocol.KmhRouter.OutboundForTest = (cl, kind, data) => heard.Add(kind);
                try
                {
                    ChatModerationStore.SetBlock(me, pal, true, out _);
                    cfgB.Blocking.Enabled = false;
                    bool lifted = !ChatModerationStore.Enforces(me, pal) && ChatModerationStore.EnforcedSetFor(me).Count == 0;
                    bool listKept = ChatModerationStore.BlockedBy(me).Contains(pal);
                    ServerClient client = new ServerClient(null, null, createListener: false);
                    client.GetData<UserFile>(new UserFile { Username = me });
                    typeof(ChatHandler).GetMethod("OnBlock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                        .Invoke(null, new object[] { client, new SubProtocol.KmhEnvelope(SubProtocol.KmhProtocol.Kind.ChatBlock, new { username = pal, on = false }) });
                    bool unblockedWhileOff = !ChatModerationStore.IsBlocked(me, pal);
                    ChatModerationStore.SetBlock(me, pal, true, out _);
                    cfgB.Blocking.Enabled = true;
                    bool restored = ChatModerationStore.Enforces(me, pal);
                    r.Add(("Chat: blocking switched off enforces nothing and deletes nothing; unblocking still works; switching back restores",
                           lifted && listKept && unblockedWhileOff && restored,
                           $"not enforced={lifted} list kept={listKept} unblock while off={unblockedWhileOff} restored={restored}"));

                    // A changed line re-sent to everyone: the blocker gets a filtered history, everyone else one shared copy.
                    var verified = typeof(ServerClient).GetField("<IsVerified>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    ServerClient Online(string user)
                    {
                        var c = new ServerClient(null, null, createListener: false);
                        verified.SetValue(c, true);
                        c.GetData<UserFile>(new UserFile { Username = user });
                        Network.ServerClients[c] = 0;
                        return c;
                    }
                    ChatMessage line = ChatStore.Post(pal, ChatChannels.Server, "selftest rebroadcast", null, "selftest", out _);
                    ServerClient blocker = Online(me), plainA = Online(pal), plainB = Online(nobody);
                    var got = new Dictionary<ServerClient, object>();
                    SubProtocol.KmhRouter.OutboundForTest = (cl, kind, data) => { if (kind == SubProtocol.KmhProtocol.Kind.ChatSnapshot) lock (got) got[cl] = data; };
                    try { ChatHandler.RebroadcastServerChannel(); }
                    finally
                    {
                        foreach (ServerClient c in new[] { blocker, plainA, plainB }) Network.ServerClients.TryRemove(c, out _);
                        if (line != null) ChatStore.Remove(ChatChannels.Server, line.Id);
                    }
                    bool Holds(ServerClient c) => got.TryGetValue(c, out object d)
                        && d.GetType().GetProperty("messages")?.GetValue(d) is List<ChatMessage> ms && ms.Exists(m => m.Id == line?.Id);
                    bool blockerFiltered = line != null && got.ContainsKey(blocker) && !Holds(blocker) && Holds(plainA) && Holds(plainB);
                    bool shared = got.TryGetValue(plainA, out object da) && got.TryGetValue(plainB, out object db) && ReferenceEquals(da, db);
                    r.Add(("Chat: a re-sent history leaves out what each blocker blocked and is built once for everyone else",
                           blockerFiltered && shared, $"posted={line != null} filtered={blockerFiltered} one shared copy={shared} recipients={got.Count}"));
                }
                finally
                {
                    cfgB.Blocking.Enabled = wasOn;
                    SubProtocol.KmhRouter.OutboundForTest = null;
                }
            }
            finally
            {
                Features.Guilds.GuildStore.Leave(me, out _);
                ChatModerationStore.SetBlock(me, pal, false, out _);
                Features.PlayerStats.PlayerStatsStore.RemoveUser(me);
                Features.PlayerStats.PlayerStatsStore.RemoveUser(pal);
            }

            var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "spammer" };
            var feed = new List<ChatMessage>
            {
                new ChatMessage { Id = 1, FromUsername = "amy" },
                new ChatMessage { Id = 2, FromUsername = "Spammer" },
                new ChatMessage { Id = 3, FromUsername = "bob" },
            };
            var filtered = ChatModerationStore.FilterOut(feed, blocked);
            r.Add(("Chat: blocked sender filtered from history", filtered.Count == 2 && !filtered.Exists(m => m.Id == 2), $"kept {filtered.Count}"));

            // Each request rebuilds a snapshot under a store lock, so the cap stops one client stalling everyone.
            r.Add(("Router: snapshot requests count toward the flood cap",
                   SubProtocol.KmhRouter.CountsTowardInboundCap(SubProtocol.KmhProtocol.Kind.TreasuryRequest)
                   && SubProtocol.KmhRouter.CountsTowardInboundCap(SubProtocol.KmhProtocol.Kind.MarketplaceRequest)
                   && SubProtocol.KmhRouter.CountsTowardInboundCap(SubProtocol.KmhProtocol.Kind.GuildRequest), ""));
            r.Add(("Router: mutations count toward the flood cap",
                   SubProtocol.KmhRouter.CountsTowardInboundCap(SubProtocol.KmhProtocol.Kind.TreasuryDepositSilver)
                   && SubProtocol.KmhRouter.CountsTowardInboundCap(SubProtocol.KmhProtocol.Kind.MarketplaceBuy), ""));
            r.Add(("Router: only handshake + diagnostics are exempt",
                   !SubProtocol.KmhRouter.CountsTowardInboundCap(SubProtocol.KmhProtocol.Kind.Ping)
                   && !SubProtocol.KmhRouter.CountsTowardInboundCap(SubProtocol.KmhProtocol.Kind.HelloAck)
                   && !SubProtocol.KmhRouter.CountsTowardInboundCap(null), ""));
            // A ping answers with a pong and an ack re-sends the hello, so exempt from the feature cap is not uncapped.
            r.Add(("Router: the exempt kinds have a cap of their own",
                   SubProtocol.KmhRouter.MaxHandshakePerWindow > 0
                   && SubProtocol.KmhRouter.MaxHandshakePerWindow < SubProtocol.KmhRouter.MaxInboundPerWindow,
                   $"{SubProtocol.KmhRouter.MaxHandshakePerWindow}/{SubProtocol.KmhRouter.HandshakeWindowSeconds}s "
                 + $"vs feature {SubProtocol.KmhRouter.MaxInboundPerWindow}/{SubProtocol.KmhRouter.InboundWindowSeconds}s"));

            // The list is rewritten per change with no check the target exists, so the ceiling is what stops a disk fill.
            r.Add(("Chat: block list refuses additions at the ceiling",
                   ChatModerationStore.AtBlockLimit(200, 200) && ChatModerationStore.AtBlockLimit(201, 200), ""));
            r.Add(("Chat: under the ceiling still accepts", !ChatModerationStore.AtBlockLimit(199, 200), ""));
            r.Add(("Chat: a 0/negative ceiling means unlimited, not locked out",
                   !ChatModerationStore.AtBlockLimit(9999, 0) && !ChatModerationStore.AtBlockLimit(9999, -1), ""));

            // The ceiling bounds the list's size but not one name being toggled forever, rewriting the file each time.
            var churn = new Util.KmhRateWindow();
            long churnAt = System.DateTime.UtcNow.Ticks;
            var churnCfg = new ChatConfig
            {
                Blocking = new ChatBlocking { MaxChangesPerWindow = 20, ChangeWindowSeconds = 60 },
            };
            int refused = 0;
            for (int i = 0; i < 30; i++)
                if (ChatModerationStore.RefuseForChurn(churn, "griefer", true, churnAt, churnCfg)) refused++;
            r.Add(("Chat: block-list churn is refused past the window cap", refused == 10, $"{30 - refused} of 30 allowed"));
            r.Add(("Chat: the window slides, so churn throttles rather than locks out",
                   !ChatModerationStore.RefuseForChurn(churn, "griefer", true,
                       churnAt + System.TimeSpan.FromSeconds(61).Ticks, churnCfg), ""));
            r.Add(("Chat: one player's churn does not throttle another",
                   !ChatModerationStore.RefuseForChurn(churn, "bystander", true, churnAt, churnCfg), ""));
            // A repeat of something already set rewrites nothing, so it must not burn the player's own allowance.
            var quiet = new Util.KmhRateWindow();
            int noOpRefusals = 0;
            for (int i = 0; i < 100; i++)
                if (ChatModerationStore.RefuseForChurn(quiet, "amy", false, churnAt, churnCfg)) noOpRefusals++;
            r.Add(("Chat: a no-op block change is never charged", noOpRefusals == 0
                   && !ChatModerationStore.RefuseForChurn(quiet, "amy", true, churnAt, churnCfg), $"{noOpRefusals} refused"));

            var cfg = new ChatConfig
            {
                Limits = new ChatLimits { MaxMessageLength = 100000, MaxSendsPerWindow = 0,
                                          SendWindowSeconds = -5, RetentionHours = 99999 },
                Blocking = new ChatBlocking { MaxChangesPerWindow = 0, ChangeWindowSeconds = 99999 },
            };
            cfg.Clamp();
            r.Add(("Chat: block-churn limits clamped too",
                   cfg.Blocking.MaxChangesPerWindow >= 1 && cfg.Blocking.ChangeWindowSeconds <= 3600,
                   $"{cfg.Blocking.MaxChangesPerWindow}/{cfg.Blocking.ChangeWindowSeconds}s"));
            bool clampOk = cfg.Limits.MaxMessageLength <= 4000 && cfg.Limits.MaxSendsPerWindow >= 1
                        && cfg.Limits.SendWindowSeconds >= 1 && cfg.Limits.RetentionHours <= 720;
            r.Add(("Chat: config limits clamped to sane range", clampOk,
                   $"len={cfg.Limits.MaxMessageLength} rate={cfg.Limits.MaxSendsPerWindow}/{cfg.Limits.SendWindowSeconds}s ret={cfg.Limits.RetentionHours}h"));

            bool relayGuard =
                   KmhChatDiscordBridge.ShouldRelayOutbound(new ChatMessage { Origin = "ingame", Channel = ChatChannels.Server })
                && !KmhChatDiscordBridge.ShouldRelayOutbound(new ChatMessage { Origin = "discord", Channel = ChatChannels.Server })
                && !KmhChatDiscordBridge.ShouldRelayOutbound(new ChatMessage { Origin = "ingame", Channel = ChatChannels.Guild("W") });
            r.Add(("Chat: Discord outbound loop guard (ingame server only)", relayGuard, ""));

            string simLine, personLine;
            using (Features.Simulation.SimulatedAccounts.UseForTest(new Features.Simulation.SimulatedAccountsFile { Accounts = new List<string> { "SimWren" } }))
            {
                simLine = KmhChatDiscordBridge.LineFor("simwren", "hello");
                personLine = KmhChatDiscordBridge.LineFor("Ada", "hello");
            }
            r.Add(("Chat: a simulated playtest account says so in its Discord line; a person's line is unchanged",
                   simLine.Contains("[SIM]") && !personLine.Contains("[SIM]") && personLine.EndsWith(": hello"), $"'{simLine}' / '{personLine}'"));

            var win = new KMHServerAddon.Util.KmhRateWindow();
            long t0 = DateTime.UtcNow.Ticks;
            bool w1 = win.Allow("bob", t0, 2, 30) && win.Allow("bob", t0, 2, 30);
            bool w2 = !win.Allow("bob", t0, 2, 30);
            bool w3 = win.Allow("amy", t0, 2, 30);
            bool w4 = win.Allow("bob", t0 + TimeSpan.FromSeconds(31).Ticks, 2, 30);
            r.Add(("Chat: shared rate window (per-user, slides, refuses over cap)", w1 && w2 && w3 && w4, $"{w1}{w2}{w3}{w4}"));

            KmhChatDiscordBridge.ResetQueueForTest();
            KmhChatDiscordBridge.EnqueueForTest("one");
            KmhChatDiscordBridge.EnqueueForTest("two");
            KmhChatDiscordBridge.EnqueueForTest("three");
            string batch = KmhChatDiscordBridge.TakeBatchForTest();
            bool ordered = batch == "one\ntwo\nthree";
            bool drained = KmhChatDiscordBridge.TakeBatchForTest() == null;
            r.Add(("Chat: Discord relay batches in order then drains", ordered && drained, $"'{batch?.Replace("\n", "|")}'"));

            KmhChatDiscordBridge.ResetQueueForTest();
            for (int i = 0; i < 260; i++) KmhChatDiscordBridge.EnqueueForTest($"line{i}");
            string over = KmhChatDiscordBridge.TakeBatchForTest();
            bool notedDrop = over != null && over.Contains("omitted");
            r.Add(("Chat: Discord relay reports dropped lines when behind", notedDrop, notedDrop ? "overflow noted" : "overflow SILENT"));
            KmhChatDiscordBridge.ResetQueueForTest();

            bool identity = KmhChatDiscordBridge.ResolveSender("Alice", "al#1") == "Alice"
                         && KmhChatDiscordBridge.ResolveSender(null, "al#1") == "al#1"
                         && KmhChatDiscordBridge.ResolveSender(null, "") == "Discord";
            r.Add(("Chat: Discord sender identity (linked wins, else display)", identity, ""));

            // An unlinked Discord display that matches a real account must not be shown as that account.
            string spoof = KmhChatDiscordBridge.ResolveSender(null, "Alice", displayIsTakenName: true);
            bool noSpoof = spoof != "Alice" && spoof.Contains("Alice");
            r.Add(("Chat: unlinked Discord name matching an account is disambiguated", noSpoof, spoof));

            // Playtime is a client's claim, so the wall clock decides how much of it is believable.
            long tNow = DateTime.UtcNow.Ticks;
            long tMinuteAgo = DateTime.UtcNow.AddMinutes(-1).Ticks;
            bool clamps = Features.PlayerStats.PlayerStatsStore.Believable(3600, tMinuteAgo, tNow) <= 62
                       && Features.PlayerStats.PlayerStatsStore.Believable(30, tMinuteAgo, tNow) == 30
                       && Features.PlayerStats.PlayerStatsStore.Believable(99999, 0, tNow)
                              == Features.PlayerStats.PlayerStatsStore.MaxReportSeconds
                       && Features.PlayerStats.PlayerStatsStore.Believable(0, tMinuteAgo, tNow) == 0
                       && Features.PlayerStats.PlayerStatsStore.Believable(-5, tMinuteAgo, tNow) == 0;
            r.Add(("Standings: reported playtime can never outrun the time that actually passed", clamps,
                   Features.PlayerStats.PlayerStatsStore.Believable(3600, tMinuteAgo, tNow).ToString()));

            string burst = "selftest_active_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            try
            {
                Features.PlayerStats.PlayerStatsStore.EnsurePlayer(burst);
                Features.PlayerStats.PlayerStatsStore.AddActiveSeconds(burst, 1, out long firstCredit);
                long fromBurst = 0;
                for (int i = 0; i < 50; i++) { Features.PlayerStats.PlayerStatsStore.AddActiveSeconds(burst, 1, out long c); fromBurst += c; }
                r.Add(("Standings: a burst of tiny playtime reports earns no more than the time that passed", fromBurst <= 1,
                       $"first={firstCredit}s, then {fromBurst}s from 50 reports in a moment"));
            }
            finally { Features.PlayerStats.PlayerStatsStore.RemoveUser(burst); }

            // Connected time is measured here rather than claimed, so only a clock that jumps can distort it.
            // From tNow, not a fresh clock: the burst above saves to disk, and under load that alone took two seconds.
            long tHourAgo = tNow - TimeSpan.FromHours(1).Ticks;
            bool rolls = Features.PlayerStats.PlayerStatsStore.Rollable(tHourAgo, tNow) >= 3599
                      && Features.PlayerStats.PlayerStatsStore.Rollable(tHourAgo, tNow) <= 3601
                      && Features.PlayerStats.PlayerStatsStore.Rollable(0, tNow) == 0
                      && Features.PlayerStats.PlayerStatsStore.Rollable(tNow, tMinuteAgo) == 0
                      && Features.PlayerStats.PlayerStatsStore.Rollable(1, tNow)
                             == Features.PlayerStats.PlayerStatsStore.MaxSessionRollSeconds;
            r.Add(("Standings: a session credits the time it really ran, and a clock jump is capped", rolls,
                   Features.PlayerStats.PlayerStatsStore.Rollable(tHourAgo, tNow).ToString()));

            // RWT logs a rejoin in before the dropped connection's disconnect runs.
            string rejoiner = "selftest_presence_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            object oldLink = new object(), newLink = new object();
            bool kept, ended;
            try
            {
                Features.PlayerStats.PlayerStatsStore.BeginSession(rejoiner, oldLink);
                Features.PlayerStats.PlayerStatsStore.BeginSession(rejoiner, newLink);
                long creditedOld = Features.PlayerStats.PlayerStatsStore.RollSession(rejoiner, ending: true, owner: oldLink);
                kept = creditedOld == 0 && Features.PlayerStats.PlayerStatsStore.OnlineNow().Contains(rejoiner);
                Features.PlayerStats.PlayerStatsStore.RollSession(rejoiner, ending: true, owner: newLink);
                ended = !Features.PlayerStats.PlayerStatsStore.OnlineNow().Contains(rejoiner);
            }
            finally { Features.PlayerStats.PlayerStatsStore.RollSession(rejoiner, ending: true); }
            r.Add(("Standings: a dropped connection's late disconnect leaves the rejoined session online", kept && ended,
                   $"keptAfterOldDisconnect={kept} endedByItsOwnDisconnect={ended}"));

            return r;
        }
    }
}
