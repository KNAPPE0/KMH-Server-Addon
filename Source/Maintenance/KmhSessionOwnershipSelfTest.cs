using System;
using System.Collections.Generic;
using KMHServerAddon.Features.Transport;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Maintenance
{
    // Two ServerClients on one username is the zombie-connection shape; built directly, as no live handshake does it.
    internal static class KmhSessionOwnershipSelfTest
    {
        private const string ProbeKind = "kmh.selftest.session_probe";

        // VerifyClient() logs through RWT's Printer, which has no console out here, so the flag is set directly.
        private static readonly System.Reflection.FieldInfo VerifiedField =
            typeof(ServerClient).GetField("<IsVerified>k__BackingField",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        private static ServerClient Session(string username)
        {
            ServerClient c = new ServerClient(null, null, createListener: false);
            VerifiedField.SetValue(c, true);
            c.GetData<UserFile>(new UserFile { Username = username });
            Features.Enforcement.EnforcementAdmission.AdmitUnheldForTest(c);
            return c;
        }

        private static void Login(ServerClient c)  => Network.ServerClients[c] = 0;
        private static void Logout(ServerClient c) => Network.ServerClients.TryRemove(c, out _);

        public static List<(string, bool, string)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe)
            {
                try { (bool ok, string detail) = probe(); r.Add((name, ok, detail)); }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally { KmhApiServer.ResetForTest(); }
            }

            KmhApiServer.SetRunningForTest(true);
            try
            {
                Check("Session: liveness follows the session, not the name", () =>
                {
                    ServerClient a = Session("taz"), b = Session("taz");
                    Login(a);
                    bool aLive = KmhRouter.IsLive(a), bDead = !KmhRouter.IsLive(b);
                    Logout(a); Login(b);
                    bool aNowDead = !KmhRouter.IsLive(a), bNowLive = KmhRouter.IsLive(b);
                    Logout(b);
                    return (aLive && bDead && aNowDead && bNowLive,
                        aLive && bDead && aNowDead && bNowLive
                            ? "A live then dead, B dead then live, both named taz throughout"
                            : $"A={aLive}/{aNowDead} B={bDead}/{bNowLive} - liveness is not session-exact");
                });

                Check("Session: an unverified client is never live", () =>
                {
                    ServerClient c = new ServerClient(null, null, createListener: false);
                    c.GetData<UserFile>(new UserFile { Username = "taz" });
                    Login(c);
                    bool dead = !KmhRouter.IsLive(c);
                    Logout(c);
                    return (dead, dead ? "in ServerClients but unverified -> not live" : "an unverified session read as live");
                });

                Check("API: a push resolves the connection of that exact session", () =>
                {
                    ServerClient a = Session("taz"), b = Session("taz");
                    Login(a);
                    KmhApiServer.RegisterForTest("taz", a);
                    bool aHas = KmhApiServer.IsRegisteredFor(a), bHasNot = !KmhApiServer.IsRegisteredFor(b);
                    // B reconnects and takes over the registry slot; A's push must stop resolving, not follow the name.
                    Logout(a); Login(b);
                    KmhApiServer.RegisterForTest("taz", b);
                    bool aGone = !KmhApiServer.IsRegisteredFor(a), bNow = KmhApiServer.IsRegisteredFor(b);
                    Logout(b);
                    return (aHas && bHasNot && aGone && bNow,
                        aHas && bHasNot && aGone && bNow
                            ? "a push for A never travels over B's socket, and B's never over A's"
                            : $"A={aHas}/{aGone} B={bHasNot}/{bNow} - the API is still addressed by name");
                });

                Check("API: a failed write drops the connection instead of leaving it registered", () =>
                {
                    ServerClient a = Session("taz");
                    Login(a);
                    KmhApiServer.RegisterForTest("taz", a);
                    bool live = KmhApiServer.IsConnected(a);
                    // No stream, so the write throws as a reset socket would - on the writer, just after the send.
                    KmhApiServer.SendResult first  = KmhApiServer.Send(a, new KmhEnvelope(ProbeKind, null));
                    var waited = System.Diagnostics.Stopwatch.StartNew();
                    while (KmhApiServer.IsRegisteredFor(a) && waited.ElapsedMilliseconds < 2000) System.Threading.Thread.Sleep(5);
                    bool dropped = !KmhApiServer.IsRegisteredFor(a) && !KmhApiServer.IsConnected(a);
                    KmhApiServer.SendResult second = KmhApiServer.Send(a, new KmhEnvelope(ProbeKind, null));
                    Logout(a);
                    bool ok = live && first == KmhApiServer.SendResult.Sent
                           && dropped && second == KmhApiServer.SendResult.NotConnected;
                    return (ok, ok
                        ? $"the failed write deregistered it within {waited.ElapsedMilliseconds} ms; the next send never touches the dead socket"
                        : $"live={live} first={first} dropped={dropped} second={second} - a dead socket stays registered and every later send retries it");
                });

                Check("API: closing a session leaves a namesake's connection alone", () =>
                {
                    ServerClient a = Session("taz"), b = Session("taz");
                    Login(b);
                    KmhApiServer.RegisterForTest("taz", b);
                    // A's teardown arrives late, after B has already logged in and claimed the slot.
                    KmhApiServer.CloseForSession(a);
                    bool survived = KmhApiServer.IsRegisteredFor(b);
                    Logout(b);
                    return (survived, survived ? "late teardown of A did not close B" : "A's teardown closed B's connection");
                });

                Check("API: a token dies with the session that minted it", () =>
                {
                    ServerClient a = Session("taz");
                    Login(a);
                    string token = KmhApiServer.IssueToken(a);
                    bool minted = !string.IsNullOrEmpty(token);
                    Logout(a);
                    bool refused = !KmhApiServer.TryConsumeTokenForTest(token, out _, out _);
                    return (minted && refused, minted && refused
                        ? "an unused token stops authenticating the moment its session ends"
                        : $"minted={minted} refused={refused}");
                });

                Check("API: an old token still reconnects while the session that minted it is live", () =>
                {
                    ServerClient a = Session("taz");
                    Login(a);
                    string token = KmhApiServer.IssueToken(a);
                    KmhApiServer.AgeTokensForTest(TimeSpan.FromHours(2));
                    bool kept = KmhApiServer.TryConsumeTokenForTest(token, out string user, out ServerClient owner) && ReferenceEquals(owner, a);
                    Logout(a);
                    return (kept, kept ? $"a two-hour-old token authenticated {user}'s live session" : "AN OLD TOKEN WAS REFUSED WHILE ITS SESSION WAS LIVE");
                });

                Check("API: a token cannot be inherited by a later session of the same name", () =>
                {
                    ServerClient a = Session("taz"), b = Session("taz");
                    Login(a);
                    string token = KmhApiServer.IssueToken(a);
                    Logout(a); Login(b);
                    bool refused = !KmhApiServer.TryConsumeTokenForTest(token, out _, out _);
                    Logout(b);
                    return (refused, refused ? "A's credential does not authenticate B" : "B AUTHENTICATED WITH A'S TOKEN");
                });

                Check("API: disconnect revokes that session's outstanding tokens", () =>
                {
                    ServerClient a = Session("taz"), b = Session("kim");
                    Login(a); Login(b);
                    KmhApiServer.IssueToken(a);
                    KmhApiServer.IssueToken(b);
                    int before = KmhApiServer.OutstandingTokensForTest;
                    KmhApiServer.CloseForSession(a);
                    int after = KmhApiServer.OutstandingTokensForTest;
                    Logout(a); Logout(b);
                    return (before == 2 && after == 1, $"outstanding {before} -> {after} (expected 2 -> 1: only A's revoked)");
                });

                Check("API: a session holds one credential, not one per hello", () =>
                {
                    ServerClient a = Session("taz");
                    Login(a);
                    string first = KmhApiServer.IssueToken(a);
                    string again = KmhApiServer.IssueToken(a);   // the handshake re-sends the hello once
                    int outstanding = KmhApiServer.OutstandingTokensForTest;
                    Logout(a);
                    return (first == again && outstanding == 1,
                        first == again && outstanding == 1
                            ? "the re-sent hello reuses the unconsumed token instead of leaving a spare valid"
                            : $"outstanding={outstanding}, same={first == again}");
                });

                Check("API: a consumed token is not reissued", () =>
                {
                    ServerClient a = Session("taz");
                    Login(a);
                    string first = KmhApiServer.IssueToken(a);
                    KmhApiServer.TryConsumeTokenForTest(first, out _, out _);
                    string next = KmhApiServer.IssueToken(a);
                    Logout(a);
                    return (!string.IsNullOrEmpty(next) && next != first,
                        next != first ? "a fresh credential is minted once the previous one is used"
                                      : "the same one-use token came back after being consumed");
                });

                Check("Transport: a half-sent transfer cannot finish on the next session", () =>
                {
                    ServerClient a = Session("taz"), b = Session("taz");
                    Login(a);
                    KmhHandshakeHandler.MarkCompatible(a);
                    KmhHandshakeHandler.MarkCompatible(b);
                    int delivered = 0;
                    KmhRouter.RegisterHandler(ProbeKind, (_, __) => delivered++);

                    List<KmhEnvelope> parts = KmhFragments.Split(ProbeKind, new KmhEnvelope(ProbeKind, new { pad = new string('x', 90_000) }).Serialize(), 64 * 1024);
                    if (parts == null || parts.Count < 2) return (false, $"probe payload split into {parts?.Count ?? 0} part(s), needs at least 2");

                    for (int i = 0; i < parts.Count - 1; i++) KmhRouter.HandleInbound(a, parts[i]);
                    Logout(a);
                    KmhRouter.ForgetPeer(a);           // the session teardown the disconnect hook performs
                    Login(b);
                    KmhRouter.HandleInbound(b, parts[parts.Count - 1]);
                    int afterOrphan = delivered;

                    foreach (KmhEnvelope p in parts) KmhRouter.HandleInbound(b, p);
                    int afterOwn = delivered;
                    Logout(b);
                    KmhRouter.ForgetPeer(b);
                    return (afterOrphan == 0 && afterOwn == 1,
                        afterOrphan == 0 && afterOwn == 1
                            ? "A's orphaned parts assembled nothing; B's own transfer still completed"
                            : $"delivered {afterOrphan} from A's leftovers, {afterOwn - afterOrphan} from B's own");
                });

                Check("Treasury: a deposit approval belongs to the session it was given to", () =>
                {
                    ServerClient a = Session("taz"), b = Session("taz");
                    Login(a); Login(b);
                    string token = Features.Treasury.TreasuryHandler.IssuePreflightForTest(a, "taz", "silver", 500, "", 0);
                    // Same player, same shape, wrong session: an approval waives the cooldown and the per-deposit cap.
                    bool bRefused = !Features.Treasury.TreasuryHandler.ConsumePreflightForTest(b, "taz", "silver", 500, "", 0, token);
                    string token2 = Features.Treasury.TreasuryHandler.IssuePreflightForTest(a, "taz", "silver", 500, "", 0);
                    bool aAccepted = Features.Treasury.TreasuryHandler.ConsumePreflightForTest(a, "taz", "silver", 500, "", 0, token2);
                    Logout(a); Logout(b);
                    return (bRefused && aAccepted,
                        bRefused && aAccepted ? "B cannot spend A's approval; A still can"
                                              : $"bRefused={bRefused} aAccepted={aAccepted}");
                });

                Check("Treasury: an approval does not outlive its session", () =>
                {
                    ServerClient a = Session("taz");
                    Login(a);
                    Features.Treasury.TreasuryHandler.IssuePreflightForTest(a, "taz", "silver", 500, "", 0);
                    int before = Features.Treasury.TreasuryHandler.OutstandingPreflightForTest;
                    Logout(a);
                    Features.Treasury.TreasuryHandler.ReapPreflightForTest();
                    int after = Features.Treasury.TreasuryHandler.OutstandingPreflightForTest;
                    return (before > after && after == 0, $"outstanding {before} -> {after} after the session ended");
                });

                Check("Policy: the handshake always rides chat", () =>
                {
                    bool hello = KmhRouter.IsTransportControlKind(KmhProtocol.Kind.Hello);
                    bool ack   = KmhRouter.IsTransportControlKind(KmhProtocol.Kind.HelloAck);
                    bool ping  = KmhRouter.IsTransportControlKind(KmhProtocol.Kind.Ping);
                    bool pong  = KmhRouter.IsTransportControlKind(KmhProtocol.Kind.Pong);
                    bool feature = !KmhRouter.IsTransportControlKind(KmhProtocol.Kind.TreasuryWithdrawSilver);
                    return (hello && ack && ping && pong && feature,
                        hello && ack && ping && pong && feature
                            ? "hello/ack/ping/pong are control; a treasury withdrawal is not"
                            : "the control set does not match the handshake");
                });

                Check("Policy: fallback off forbids feature traffic over chat, not the handshake", () =>
                {
                    TransportConfig saved = TransportConfig.Current;
                    try
                    {
                        TransportConfig.ApplyForTest(new TransportConfig { AllowChatTransportFallback = false });
                        bool helloOk    = KmhRouter.ChatMayCarry(KmhProtocol.Kind.Hello);
                        bool featureOff = !KmhRouter.ChatMayCarry(KmhProtocol.Kind.TreasuryWithdrawSilver);
                        TransportConfig.ApplyForTest(new TransportConfig { AllowChatTransportFallback = true });
                        bool featureOn  = KmhRouter.ChatMayCarry(KmhProtocol.Kind.TreasuryWithdrawSilver);
                        return (helloOk && featureOff && featureOn,
                            helloOk && featureOff && featureOn
                                ? "owner policy governs feature traffic only"
                                : $"hello={helloOk} featureOff={featureOff} featureOn={featureOn}");
                    }
                    finally { TransportConfig.ApplyForTest(saved); }
                });

                // Clients come out in hash order, so a guild's viewers are rarely side by side: one build per key, not per run.
                Check("Router: an interest broadcast builds once per share key, however its clients are ordered", () =>
                {
                    const string kind = "kmh.selftestshare.snapshot";
                    var clients = new List<ServerClient>();
                    string tag = Guid.NewGuid().ToString("N").Substring(0, 6);
                    for (int i = 0; i < 10; i++)
                    {
                        string user = (i % 2 == 0 ? "shareA" : "shareB") + i + "_" + tag;
                        ServerClient c = Session(user);
                        KmhInterest.Touch(user, kind);
                        Login(c);
                        clients.Add(c);
                    }
                    try
                    {
                        int builds = 0;
                        KmhRouter.BroadcastToInterested(kind, u => u.StartsWith("shareA", StringComparison.Ordinal) ? "A" : "B",
                                                        u => { builds++; return new { u }; });
                        return (builds == 2, $"{builds} build(s) for 2 keys over {clients.Count} clients");
                    }
                    finally { foreach (ServerClient c in clients) Logout(c); }
                });

                Check("Router: a treasury push copies the vault only for a player who is online, and every push site goes through it", () =>
                {
                    string tag = Guid.NewGuid().ToString("N").Substring(0, 6);
                    string online = "pushOn_" + tag, offline = "pushOff_" + tag;
                    ServerClient c = Session(online);
                    Login(c);
                    var hadOut = KmhRouter.OutboundForTest;
                    int frames = 0;
                    KmhRouter.OutboundForTest = (cl, kind, data) => { if (kind == KmhProtocol.Kind.TreasurySnapshot && ReferenceEquals(cl, c)) frames++; };
                    try
                    {
                        int b0 = Features.Treasury.TreasuryStore.SnapshotBuildsForTest;
                        bool offSent = Features.Treasury.TreasuryHandler.PushTo(offline);
                        int offBuilds = Features.Treasury.TreasuryStore.SnapshotBuildsForTest - b0;
                        bool onSent = Features.Treasury.TreasuryHandler.PushTo(online);
                        int onBuilds = Features.Treasury.TreasuryStore.SnapshotBuildsForTest - b0 - offBuilds;
                        var sites = new[]
                        {
                            ("KMHServerAddon.Maintenance.KmhInvalidation", "OnTreasuryChanged"), ("KMHServerAddon.Maintenance.ExpirySweeper", "PushTreasuryTo"),
                            ("KMHServerAddon.Features.Marketplace.MarketplaceHandler", "PushTreasuryTo"), ("KMHServerAddon.Features.WantBoard.WantHandler", "PushUser"),
                            ("KMHServerAddon.Features.Auctions.AuctionHandler", "PushUser"), ("KMHServerAddon.Features.Mail.MailHandler", "PushUser"),
                            ("KMHServerAddon.Features.Quests.QuestHandler", "SendTreasurySnapshotToUsername"),
                        };
                        var unwired = new List<string>();
                        foreach ((string type, string method) in sites)
                        {
                            List<string> calls = KmhIlReader.CallsMadeBy(type, method);
                            if (!calls.Contains("PushTo") || calls.Contains("GetSnapshotFor")) unwired.Add(type.Substring(type.LastIndexOf('.') + 1) + "." + method);
                        }
                        bool ok = !offSent && offBuilds == 0 && onSent && onBuilds == 1 && frames == 1 && unwired.Count == 0;
                        return (ok, $"offline: sent={offSent} copies={offBuilds}; online: sent={onSent} copies={onBuilds} frames={frames}"
                                  + (unwired.Count > 0 ? "; not through PushTo: " + string.Join(", ", unwired) : ""));
                    }
                    finally { KmhRouter.OutboundForTest = hadOut; Logout(c); }
                });

                Check("Reputation: a broadcast goes out only when what clients hold would change, or when a reply may have landed after one", () =>
                {
                    string who = "repHold_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                    var hadOut = KmhRouter.OutboundForTest;
                    KmhRouter.OutboundForTest = (cl, kind, data) => { };
                    try
                    {
                        Features.Reputation.ReputationHandler.ForgetHeldForTest();
                        int b0 = Features.Reputation.ReputationHandler.BroadcastsForTest;
                        int Sent() => Features.Reputation.ReputationHandler.BroadcastsForTest - b0;
                        Features.Reputation.ReputationHandler.BroadcastSnapshot();
                        Features.Reputation.ReputationHandler.BroadcastSnapshot();
                        int unchanged = Sent();
                        Features.Reputation.ReputationStore.RecordCompleted(who);
                        Features.Reputation.ReputationHandler.BroadcastSnapshot();
                        int changed = Sent();
                        Features.Reputation.ReputationHandler.NoteSent("an older list");
                        Features.Reputation.ReputationHandler.BroadcastSnapshot();
                        int afterStale = Sent();
                        Features.Reputation.ReputationHandler.NoteSent(null);
                        Features.Reputation.ReputationHandler.BroadcastSnapshot();
                        int afterFailed = Sent();
                        // A socketless session refuses the frame, so a broadcast that reached nobody leaves nobody holding it.
                        ServerClient gone = Session("repGone_" + who);
                        Login(gone);
                        KmhRouter.OutboundForTest = null;
                        try
                        {
                            Features.Reputation.ReputationHandler.ForgetHeldForTest();
                            Features.Reputation.ReputationHandler.BroadcastSnapshot();
                            Features.Reputation.ReputationHandler.BroadcastSnapshot();
                        }
                        finally { KmhRouter.OutboundForTest = (cl, kind, data) => { }; Logout(gone); }
                        int afterUndelivered = Sent();
                        bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Reputation.ReputationHandler", "SendSnapshotTo").Contains("NoteSent");
                        bool ok = unchanged == 1 && changed == 2 && afterStale == 3 && afterFailed == 4 && afterUndelivered == 6 && wired;
                        return (ok, $"broadcasts: unchanged twice={unchanged} (1), after a score change={changed} (2), after a stale reply={afterStale} (3), "
                                  + $"after a failed reply={afterFailed} (4), twice after one that reached nobody={afterUndelivered} (6); reply noted={wired}");
                    }
                    finally
                    {
                        KmhRouter.OutboundForTest = hadOut;
                        Features.Reputation.ReputationStore.RemoveUser(who);
                        Features.Reputation.ReputationHandler.ForgetHeldForTest();
                    }
                });

                Check("Notices: a gathered set is written once and delivered after that write, and a nested gather waits for the outer one", () =>
                {
                    string tag = Guid.NewGuid().ToString("N").Substring(0, 6);
                    string online = "noteOn_" + tag, offline = "noteOff_" + tag;
                    ServerClient c = Session(online);
                    Login(c);
                    var events = new List<string>();
                    var hadOut = KmhRouter.OutboundForTest;
                    KmhRouter.OutboundForTest = (cl, kind, data) => { if (kind == KmhProtocol.Kind.NotifyQueued) events.Add("send"); };
                    int inside, afterInner;
                    try
                    {
                        using (Persistence.JsonFileStore.FailWritesForTest(p => { if (p == Persistence.KmhDataPaths.NotificationsFile) events.Add("write"); return null; }))
                        {
                            using (Features.Notifications.KmhNotify.GatherOnThisThread())
                            {
                                using (Features.Notifications.KmhNotify.GatherOnThisThread())
                                    for (int i = 0; i < 3; i++) Features.Notifications.KmhNotify.ToUser(online, "neutral", "gathered " + i, "selftest");
                                afterInner = events.Count;
                                Features.Notifications.KmhNotify.ToUser(offline, "neutral", "gathered offline", "selftest");
                                inside = events.Count;
                            }
                        }
                        int writes = events.FindAll(e => e == "write").Count, sends = events.FindAll(e => e == "send").Count;
                        bool queuedOffline = Features.Notifications.NotificationStore.PeekForUser(offline).Count == 1;
                        var sites = new[] { ("KMHServerAddon.Maintenance.ExpirySweeper", "Tick", 1), ("KMHServerAddon.Features.Auctions.AuctionHandler", "NotifySettled", -1),
                                            ("KMHServerAddon.Features.Guilds.GuildHandler", "TellOtherGuild", -1) };
                        var unwired = new List<string>();
                        foreach ((string type, string method, int args) in sites)
                            if (!KmhIlReader.CallsMadeBy(type, method, args).Contains("GatherOnThisThread")) unwired.Add(method);
                        // This session acks nothing, so its notices are drained, which is the one write after the gather's own.
                        bool ok = afterInner == 0 && inside == 0 && writes == 2 && sends == 1 && events.Count > 0 && events[0] == "write"
                               && queuedOffline && unwired.Count == 0;
                        return (ok, $"inside the nested gather={afterInner} and the outer={inside} events (0); then {string.Join(",", events)} "
                                  + $"(write,write,send expected); offline still queued={queuedOffline}"
                                  + (unwired.Count > 0 ? "; not gathering: " + string.Join(", ", unwired) : ""));
                    }
                    finally
                    {
                        KmhRouter.OutboundForTest = hadOut;
                        Logout(c);
                        Features.Notifications.NotificationStore.ClearUser(online);
                        Features.Notifications.NotificationStore.ClearUser(offline);
                    }
                });

                Check("Join: the join snapshots go once per connection, not once per hello ack, and not at all to a client that hydrates itself", () =>
                {
                    string tag = Guid.NewGuid().ToString("N").Substring(0, 6);
                    ServerClient plain = Session("joinPlain_" + tag), hydrating = Session("joinSelf_" + tag);
                    var joinKinds = new HashSet<string> { KmhProtocol.Kind.LinkedAccountsSnapshot, KmhProtocol.Kind.ReputationSnapshot, KmhProtocol.Kind.EnforcementSnapshot };
                    var sent = new Dictionary<ServerClient, int> { [plain] = 0, [hydrating] = 0 };
                    var hadOut = KmhRouter.OutboundForTest;
                    var enforcement = Features.Enforcement.EnforcementConfig.Current;
                    bool hadEnforcement = enforcement.Enabled;
                    KmhRouter.OutboundForTest = (cl, kind, data) => { if (joinKinds.Contains(kind) && sent.ContainsKey(cl)) sent[cl]++; };
                    KmhEnvelope Ack(params string[] caps)
                    {
                        KmhEnvelope e = KmhEnvelope.ParseForTest(new
                        {
                            v = KmhProtocol.CurrentVersion, rimworld = Features.Global.GlobalStatusProbe.RimWorldVersion(),
                            // What a current client reports; the bare protocol build "1.4.0" is an older release, now refused.
                            client_build = KmhHandshakeHandler.ClientRelease + "+" + KmhHandshakeHandler.NeededBuild, client_capabilities = caps,
                        });
                        e.Kind = KmhProtocol.Kind.HelloAck;
                        return e;
                    }
                    try
                    {
                        enforcement.Enabled = false;
                        // The full hello, the API link and a Comms reload: three acks on one connection.
                        for (int i = 0; i < 3; i++) KmhHandshakeHandler.HelloAckForTest(plain, Ack());
                        for (int i = 0; i < 2; i++) KmhHandshakeHandler.HelloAckForTest(hydrating, Ack(KmhClientCapabilities.SelfHydrates));
                        bool ok = sent[plain] == joinKinds.Count && sent[hydrating] == 0
                               && KmhHandshakeHandler.IsCompatible(plain) && KmhHandshakeHandler.IsCompatible(hydrating);
                        return (ok, $"join snapshots over 3 acks={sent[plain]} ({joinKinds.Count} expected, one of each); to a self-hydrating client over 2 acks={sent[hydrating]} (0)");
                    }
                    finally { KmhRouter.OutboundForTest = hadOut; enforcement.Enabled = hadEnforcement; }
                });

                Check("Join: the hello names the site catalog this server already holds, and an empty one when it holds none", () =>
                {
                    ServerClient c = Session("helloCat_" + Guid.NewGuid().ToString("N").Substring(0, 6));
                    var hellos = new List<string>();
                    var hadOut = KmhRouter.OutboundForTest;
                    var enforcement = Features.Enforcement.EnforcementConfig.Current;
                    bool hadEnforcement = enforcement.Enabled;
                    bool wasEmpty = !Features.Sites.SiteCatalogStore.HasCatalog;
                    KmhRouter.OutboundForTest = (cl, kind, data) =>
                    {
                        if (kind == KmhProtocol.Kind.Hello && ReferenceEquals(cl, c))
                            hellos.Add((string)Newtonsoft.Json.Linq.JObject.FromObject(data)["site_catalog"] ?? "(absent)");
                    };
                    try
                    {
                        enforcement.Enabled = false;
                        if (wasEmpty) KmhHandshakeHandler.SendHelloTo(c);
                        if (wasEmpty)
                            Features.Sites.SiteCatalogStore.Accept("selftest_catalog", "2-selftest", 1, 1,
                                new List<Features.Sites.Dto.SiteOutputMetadata> { new Features.Sites.Dto.SiteOutputMetadata { DefName = "Steel", Label = "steel" },
                                                                                  new Features.Sites.Dto.SiteOutputMetadata { DefName = "WoodLog", Label = "wood" } }, out _);
                        KmhHandshakeHandler.SendHelloTo(c);
                        string held = Features.Sites.SiteCatalogStore.Fingerprint;
                        bool ok = held.Length > 0 && hellos.Count == (wasEmpty ? 2 : 1) && hellos[hellos.Count - 1] == held && (!wasEmpty || hellos[0] == "");
                        return (ok, $"hellos named [{string.Join(", ", hellos)}]; held {held}" + (wasEmpty ? " (empty before, one established for the check)" : ""));
                    }
                    finally
                    {
                        KmhRouter.OutboundForTest = hadOut; enforcement.Enabled = hadEnforcement;
                        if (wasEmpty) Features.Sites.SiteCatalogStore.ResetForTest();
                    }
                });

                Check("Reputation: a board asks the ban list once, not once per row, and still drops a banned name", () =>
                {
                    string tag = Guid.NewGuid().ToString("N").Substring(0, 6);
                    string banned = "repBan_" + tag;
                    var names = new List<string>();
                    for (int i = 0; i < 20; i++) { names.Add("repRow" + i + "_" + tag); Features.Reputation.ReputationStore.EnsurePlayer(names[i]); }
                    Features.Reputation.ReputationStore.EnsurePlayer(banned);
                    Features.Moderation.BanStore.Add(new Features.Moderation.BanEntry { Username = "  " + banned.ToUpperInvariant() + " ", Reason = "selftest" }, out _);
                    var hadOut = KmhRouter.OutboundForTest;
                    Features.Reputation.Dto.ReputationSnapshot got = null;
                    ServerClient c = Session("repView_" + tag);
                    KmhRouter.OutboundForTest = (cl, kind, data) => { if (kind == KmhProtocol.Kind.ReputationSnapshot) got = data as Features.Reputation.Dto.ReputationSnapshot; };
                    try
                    {
                        int n0 = Features.Moderation.BanStore.NameSetsForTest;
                        Features.Reputation.ReputationHandler.SendSnapshotTo(c);
                        int reads = Features.Moderation.BanStore.NameSetsForTest - n0;
                        bool dropped = got != null && !got.Entries.Exists(e => string.Equals(e.Username, banned, StringComparison.OrdinalIgnoreCase));
                        bool kept = got != null && names.TrueForAll(n => got.Entries.Exists(e => e.Username == n));
                        bool ok = reads == 1 && dropped && kept;
                        return (ok, $"ban list read {reads} time(s) for {got?.Entries.Count ?? 0} rows; banned dropped={dropped}; others kept={kept}");
                    }
                    finally
                    {
                        KmhRouter.OutboundForTest = hadOut;
                        Features.Moderation.BanStore.Remove(banned, out _);
                        foreach (string n in names) Features.Reputation.ReputationStore.RemoveUser(n);
                        Features.Reputation.ReputationStore.RemoveUser(banned);
                        Features.Reputation.ReputationHandler.ForgetHeldForTest();
                    }
                });
            }
            finally { KmhApiServer.SetRunningForTest(false); KmhApiServer.ResetForTest(); }

            return r;
        }
    }
}
