using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using KMHServerAddon.Features.Global;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Maintenance
{
    // The vector below is pinned in KMH Global's CanonicalVectorTests too, so drift fails a suite, not production.
    internal static class KmhGlobalSigningSelfTest
    {
        private const string ExpectedHeartbeatVector = "304bd81bfa1697de8fc4d9bee4e3c72969d4a87b94eab8d9412f3dc9448eec46";
        // The domain check only compares domain strings, so a list added on one side only is caught by these bytes.
        private const string ExpectedModProfileVector = "b7e9d9afe9c151d108e6db7124a293e126f351603398cc7cf8fec3c83488ceba";
        // A Federation report batch carries a list of records, which the domain and field-chain checks cannot see into.
        private const string ExpectedFederationContributeVector = "5ac1d4a198c0a10cb808013b5118821f546e6d4d6f91ae6f01385c9e3030cbd1";
        // The rebind proof normalizes its code and sorts its links before signing; the key rotation is signed by two keys.
        private const string ExpectedServerRebindVector = "55459c5479fc95b7ccfe29ed7144ff968101d9e3bbd701c5d25a6803f80348ac";
        private const string ExpectedKeyRotationVector = "cb952274f32a0fe780546c4c8a062f37bd9922a47c990280f9ae5908dc989c41";
        // Global signs the v2 ticket and verifies the lookup, so each side pins the other's bytes.
        private const string ExpectedJoinTicketV2Vector = "86c6429ad923eeb7bb56bed1100cb8efcce41b16a87754a05a540430537b23bb";
        private const string ExpectedJoinTicketV2UnlinkedVector = "eb822bf156db882a1609a13b03ee6b6c6b4c1c9b0ea7951d48756a07c556de93";
        private const string ExpectedDiscordLookupVector = "4392533b7b3d7d1cbc89a1ef322024346ec4a587ffaae78b694aa0028f8596a2";

        private static KmhJoinTicket TicketV2Vector() => new KmhJoinTicket
        {
            PlayerGlobalId = "0123456789abcdef0123456789abcdef", Username = "knappe", ServerId = "fedcba9876543210fedcba9876543210",
            IssuedAtUnix = 1_792_000_000, ExpiresAtUnix = 1_792_000_120, Nonce = "ffffffffffffffffffffffffffffffff",
            Version = KmhJoinTicket.Version2, DiscordLinked = true, DiscordLinkedAtUnix = 1_791_000_000, SessionNonce = "0f1e2d3c4b5a69788796a5b4c3d2e1f0",
        };

        private static RebindProveBody RebindVector() => new RebindProveBody
        {
            Code = "ab12-cd34 ef56", ServerId = "0123456789abcdef0123456789abcdef", PublicKey = "pk:1\nwith a newline",
            IssuedAtUnix = 1_757_000_000, Nonce = "nonce-rebind",
            Links = new List<string> { new string('f', 32), new string('0', 32), new string('a', 32) },
        };

        private static FederationContributeBody ContributeVector() => new FederationContributeBody
        {
            ServerId = "0123456789abcdef0123456789abcdef", IssuedAtUnix = 1700000000, Nonce = "nonce-1", Generation = 2,
            LinkId = "fedcba9876543210fedcba9876543210", BatchId = "batch-1",
            Entries = new System.Collections.Generic.List<FederationContributionEntry>
            {
                new FederationContributionEntry { ReportId = "r-1", Category = "quest", Amount = 1,
                                                  Player = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", OccurredAtUnix = 1699999990 },
                new FederationContributionEntry { ReportId = "r-2", Category = "site", Amount = 3, Player = "", OccurredAtUnix = 1699999995 },
            },
        };

        private static ModProfileBody ModVector() => new ModProfileBody
        {
            ServerId        = "0123456789abcdef0123456789abcdef",
            IssuedAtUnix    = 1_757_000_000,
            Nonce           = "ffffffffffffffffffffffffffffffff",
            Policy          = "Enforced",
            EnforceSettings = true,
            EnforceOrder    = true,
            Required        = new[] { "Core", "Royalty" },
            Optional        = new[] { "NiceTextures" },
            // Non-empty on purpose: a side that drops either list entirely produces different bytes.
            Order           = new[] { "ludeon.rimworld", "ludeon.rimworld.royalty" },
            OrderHash       = "96B1CA5E9008E1930A5106749DFD035B1742A0C5B345C6C71AA111B60FAB45B3",
            Hash            = "deadbeef",
            Revision        = 9,
            // Field for field Global's vector: only the two pinned hashes agreeing proves both sides sign the same bytes.
            Entries = new[]
            {
                new Features.Mods.ModEntry { Name = "Core",    Role = "required", Kind = "local",
                    Id = "Core",       PackageId = "ludeon.rimworld",         Author = "Ludeon" },
                new Features.Mods.ModEntry { Name = "Royalty", Role = "required", Kind = "expansion",
                    Id = "Royalty",    PackageId = "ludeon.rimworld.royalty", Author = "Ludeon" },
                new Features.Mods.ModEntry { Name = "NiceTextures", Role = "optional", Kind = "workshop",
                    Id = "2009463077", PackageId = "someone.nicetextures",    Author = "Someone" },
            },
        };

        private static HeartbeatBody Vector() => new HeartbeatBody
        {
            ServerId         = "0123456789abcdef0123456789abcdef",
            Generation       = 3,
            Sequence         = 42,
            IssuedAtUnix     = 1_757_000_000,
            Nonce            = "ffffffffffffffffffffffffffffffff",
            Status           = "Online",
            Endpoint         = "play.example.net:5000",
            Players          = 17,
            MaxPlayers       = 64,
            RimWorldVersion  = "1.6",
            RwtVersion       = "26.8.31.1",
            KmhVersion       = "1.3.1",
            Protocol         = 2,
            Capabilities     = new List<string> { "roadworks", "frontier", "chat" },
            ManifestRevision = 9,
            ManifestHash     = "deadbeef",
            MetadataRevision = 3,
            // True rather than the default, so a side that drops the field entirely produces different bytes.
            RequiresPassword = true,
        };

        public static List<(string, bool, string)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe) => Diagnostics.KmhSelfTestResult.Check(r, name, probe);

            Check("Global: signed heartbeat bytes match Colony Nexus Global's pinned vector", () =>
            {
                string actual = Hex(SHA256.HashData(Vector().Canonical()));
                return (actual == ExpectedHeartbeatVector, actual == ExpectedHeartbeatVector
                    ? "byte-identical to the Global implementation"
                    : $"DRIFT - this server produces {actual}, Global expects {ExpectedHeartbeatVector}");
            });

            Check("Global: signed mod manifest bytes match Colony Nexus Global's pinned vector", () =>
            {
                string actual = Hex(SHA256.HashData(ModVector().Canonical()));
                return (actual == ExpectedModProfileVector, actual == ExpectedModProfileVector
                    ? "byte-identical to the Global implementation"
                    : $"DRIFT - this server produces {actual}, Global expects {ExpectedModProfileVector}");
            });

            Check("Global: signed federation report bytes match Colony Nexus Global's pinned vector", () =>
            {
                string actual = Hex(SHA256.HashData(ContributeVector().Canonical()));
                return (actual == ExpectedFederationContributeVector, actual == ExpectedFederationContributeVector
                    ? "byte-identical to the Global implementation"
                    : $"DRIFT - this server produces {actual}, Global expects {ExpectedFederationContributeVector}");
            });

            Check("Global: signed rebind proof and key rotation bytes match Colony Nexus Global's pinned vectors", () =>
            {
                string rebind = Hex(SHA256.HashData(RebindVector().Canonical()));
                RebindProveBody reordered = RebindVector();
                reordered.Links.Reverse();
                reordered.Code = "AB12CD34EF56";
                string same = Hex(SHA256.HashData(reordered.Canonical()));
                string rotation = Hex(SHA256.HashData(new RecoverBody
                {
                    ChallengeId = "c0ffee0000000000000000000000c0ff", ServerId = "0123456789abcdef0123456789abcdef", PublicKey = "pk:2",
                }.Canonical()));
                bool ok = rebind == ExpectedServerRebindVector && same == rebind && rotation == ExpectedKeyRotationVector;
                return (ok, ok ? "byte-identical to the Global implementation, whatever order the links are listed in"
                              : $"DRIFT - rebind {rebind} (reordered {same}), rotation {rotation}");
            });

            Check("Global: v2 join ticket and Discord lookup bytes match Colony Nexus Global's pinned vectors", () =>
            {
                string linked = Hex(SHA256.HashData(TicketV2Vector().Canonical()));
                KmhJoinTicket bare = TicketV2Vector();
                bare.DiscordLinked = false; bare.DiscordLinkedAtUnix = 0;
                string unlinked = Hex(SHA256.HashData(bare.Canonical()));
                string lookup = Hex(SHA256.HashData(new DiscordLookupBody
                {
                    ServerId = "0123456789abcdef0123456789abcdef", IssuedAtUnix = 1_792_000_000,
                    Nonce = "ffffffffffffffffffffffffffffffff", Generation = 3, PlayerGlobalId = "fedcba9876543210fedcba9876543210",
                }.Canonical()));
                bool ok = linked == ExpectedJoinTicketV2Vector && unlinked == ExpectedJoinTicketV2UnlinkedVector && lookup == ExpectedDiscordLookupVector;
                return (ok, ok ? "byte-identical to the Global implementation"
                              : $"DRIFT - ticket {linked}, unlinked ticket {unlinked}, lookup {lookup}");
            });

            Check("Global: the signature format is fixed-width P1363, not DER", () =>
            {
                using ECDsa key = KmhGlobalSigning.CreateKey();
                byte[] sig = KmhGlobalSigning.FromBase64Url(KmhGlobalSigning.Sign(key, Vector().Canonical()));
                bool ok = sig != null && sig.Length == KmhGlobalSigning.SignatureBytes;
                return (ok, ok ? $"{sig.Length} bytes" : $"expected {KmhGlobalSigning.SignatureBytes} bytes, got {sig?.Length ?? -1}");
            });

            Check("Global: a field's contents cannot shift the field boundary", () =>
            {
                byte[] a = KmhCanonicalPayload.For("d").Add("x\n5:y").Add("z").Build();
                byte[] b = KmhCanonicalPayload.For("d").Add("x").Add("y").Add("z").Build();
                bool ok = Hex(a) != Hex(b);
                return (ok, ok ? "length-prefixed fields are unambiguous" : "TWO DIFFERENT FIELD SPLITS PRODUCED THE SAME BYTES");
            });

            Check("Global: capability order does not change the signature, membership does", () =>
            {
                string one = KmhCanonicalPayload.HashSet(new[] { "a", "b", "c" });
                string two = KmhCanonicalPayload.HashSet(new[] { "c", "b", "a" });
                string three = KmhCanonicalPayload.HashSet(new[] { "a", "b" });
                bool ok = one == two && one != three;
                return (ok, ok ? "sorted set hash" : $"order={one == two} membership={one != three}");
            });

            Check("Global: the private key is never part of anything sent", () =>
            {
                using ECDsa key = KmhGlobalSigning.CreateKey();
                string pub = KmhGlobalSigning.ExportPublicKey(key);
                // Imported back, the exported key must be a public key only: asking it for its private scalar has to fail.
                using ECDsa sent = ECDsa.Create();
                sent.ImportSubjectPublicKeyInfo(KmhGlobalSigning.FromBase64Url(pub), out _);
                bool privateCarried;
                try { privateCarried = sent.ExportParameters(true).D != null; }
                catch (CryptographicException) { privateCarried = false; }
                bool samePoint = sent.ExportParameters(false).Q.X.AsSpan().SequenceEqual(key.ExportParameters(false).Q.X);
                return (!privateCarried && samePoint, !privateCarried ? $"registration carries the public half only (same point={samePoint})" : "THE EXPORTED KEY CONTAINS PRIVATE MATERIAL");
            });

            Check("Global: owner display reads the real display_name response field", () =>
            {
                var body = Newtonsoft.Json.Linq.JObject.Parse("{\"owner_user_id\":\"authoritative-id\",\"display_name\":\"Owner Persona\"}");
                return (KmhGlobalRegistration.ReadOwnerDisplay(body) == "Owner Persona", "display_name is display-only");
            });

            // The poll id redeems the owner's approval, so the poll path must never be logged, even on timeout.
            Check("Global: an owner link's poll id never reaches a log line", () =>
            {
                string id = Guid.NewGuid().ToString("N");
                string shown = KmhGlobalClient.Loggable($"/api/v1/owner-links/{id}/poll");
                bool hidden = shown == "/api/v1/owner-links/{id}/poll";
                bool others = KmhGlobalClient.Loggable("/api/v1/servers/heartbeat") == "/api/v1/servers/heartbeat";
                bool noRaw = true;
                foreach (string file in new[] { "Features/Global/KmhGlobalClient.cs", "Features/Global/KmhGlobalSafety.cs" })
                {
                    string src = KmhSecurityAuditSelfTest.ReadSource(file);
                    noRaw &= src != null && !System.Text.RegularExpressions.Regex.IsMatch(src, @"ServerLog\.\w+\(\$""[^""\r\n]*\{path\}");
                }
                return (hidden && others && noRaw, $"masked={hidden} othersUnchanged={others} noRawPathInLogs={noRaw}");
            });

            Check("Global: an absent owner display never prints a blank name", () =>
                (KmhGlobalRegistration.OwnerVerifiedMessage(null) == "Global: owner verified."
                    && KmhGlobalRegistration.OwnerVerifiedMessage("  ") == "Global: owner verified."
                    && KmhGlobalRegistration.OwnerVerifiedMessage("Owner") == "Global: owner verified as Owner.", "safe optional display"));

            // Tickets are trusted INSTEAD of asking Global, so every failure mode is asserted with a local pinned key.
            using (ECDsa directory = KmhGlobalSigning.CreateKey())
            {
                string pub = KmhGlobalSigning.ExportPublicKey(directory);
                string myId = new string('a', 32);
                DateTimeOffset now = DateTimeOffset.UtcNow;

                KmhDirectoryKey.ResetForTest();
                AdoptKey(pub);

                Func<string, long, KmhJoinTicket> make = (audience, expires) =>
                {
                    KmhJoinTicket t = new KmhJoinTicket
                    {
                        PlayerGlobalId = new string('b', 32), Username = "knappe", ServerId = audience,
                        IssuedAtUnix = now.ToUnixTimeSeconds(), ExpiresAtUnix = expires,
                        Nonce = Guid.NewGuid().ToString("N"), KeyFingerprint = KmhGlobalSigning.Fingerprint(pub),
                    };
                    t.Signature = KmhGlobalSigning.Sign(directory, t.Canonical());
                    return t;
                };

                long good = now.AddMinutes(2).ToUnixTimeSeconds();

                KmhJoinTicketVerifier.ResetForTest();
                Check("Global: a ticket signed for this server verifies", () =>
                    (KmhJoinTicketVerifier.Verify(make(myId, good), myId, now) == TicketResult.Ok, ""));

                Check("Global: a ticket addressed to another server is refused", () =>
                    (KmhJoinTicketVerifier.Verify(make(new string('c', 32), good), myId, now)
                        == TicketResult.WrongAudience, "KMH-CON-403"));

                Check("Global: an expired ticket is refused", () =>
                    (KmhJoinTicketVerifier.Verify(make(myId, now.AddSeconds(-1).ToUnixTimeSeconds()), myId, now)
                        == TicketResult.Expired, "KMH-CON-401"));

                Check("Global: the same ticket cannot be presented twice", () =>
                {
                    KmhJoinTicketVerifier.ResetForTest();
                    KmhJoinTicket once = make(myId, good);
                    TicketResult first = KmhJoinTicketVerifier.Verify(once, myId, now);
                    TicketResult again = KmhJoinTicketVerifier.Verify(once, myId, now);
                    return (first == TicketResult.Ok && again == TicketResult.Replayed, $"{first} then {again}");
                });

                Check("Global: a ticket with wrongly typed fields parses as malformed instead of throwing", () =>
                {
                    KmhJoinTicket odd = KmhJoinTicket.Parse(Newtonsoft.Json.Linq.JObject.Parse(
                        "{\"player_global_id\":{\"x\":1},\"username\":[1,2],\"nonce\":\"n\",\"signature\":\"s\","
                        + "\"issued_at\":\"soon\",\"expires_at\":99999999999999999999999,\"server_id\":true}"));
                    bool ok = odd != null && odd.PlayerGlobalId == "" && odd.Username == "" && odd.ServerId == ""
                           && odd.IssuedAtUnix == 0 && odd.ExpiresAtUnix == 0
                           && KmhJoinTicketVerifier.Verify(odd, myId, now) == TicketResult.Malformed;
                    return (ok, ok ? "" : $"id='{odd?.PlayerGlobalId}' issued={odd?.IssuedAtUnix} expires={odd?.ExpiresAtUnix}");
                });

                Check("Global: edited content does not survive the signature", () =>
                {
                    KmhJoinTicketVerifier.ResetForTest();
                    KmhJoinTicket t = make(myId, good);
                    t.PlayerGlobalId = new string('d', 32);
                    return (KmhJoinTicketVerifier.Verify(t, myId, now) == TicketResult.BadSignature, "KMH-CON-400");
                });

                Check("Global: a ticket from a different directory key is refused", () =>
                {
                    KmhJoinTicketVerifier.ResetForTest();
                    using ECDsa impostor = KmhGlobalSigning.CreateKey();
                    KmhJoinTicket t = make(myId, good);
                    t.Signature = KmhGlobalSigning.Sign(impostor, t.Canonical());
                    return (KmhJoinTicketVerifier.Verify(t, myId, now) == TicketResult.BadSignature, "wrong signer");
                });

                const string MySession = "a1b2c3d4e5f60718293a4b5c6d7e8f90";
                Func<string, long, bool, string, KmhJoinTicket> makeV2 = (audience, expires, linked, session) =>
                {
                    KmhJoinTicket t = make(audience, expires);
                    t.Version = KmhJoinTicket.Version2;
                    t.DiscordLinked = linked;
                    t.DiscordLinkedAtUnix = linked ? now.ToUnixTimeSeconds() - 600 : 0;
                    t.SessionNonce = session;
                    t.Signature = KmhGlobalSigning.Sign(directory, t.Canonical());
                    return t;
                };
                Newtonsoft.Json.Linq.JObject Json(KmhJoinTicket t) => new Newtonsoft.Json.Linq.JObject
                {
                    ["player_global_id"] = t.PlayerGlobalId, ["username"] = t.Username, ["server_id"] = t.ServerId,
                    ["issued_at"] = t.IssuedAtUnix, ["expires_at"] = t.ExpiresAtUnix, ["nonce"] = t.Nonce,
                    ["key_fingerprint"] = t.KeyFingerprint, ["signature"] = t.Signature, ["version"] = t.Version,
                    ["discord_linked"] = t.DiscordLinked, ["discord_linked_at"] = t.DiscordLinkedAtUnix, ["session_nonce"] = t.SessionNonce,
                };

                Check("Global: a v2 ticket verifies with its own session's nonce and says whether a Discord is linked, never which", () =>
                {
                    KmhJoinTicketVerifier.ResetForTest();
                    Newtonsoft.Json.Linq.JObject wire = Json(makeV2(myId, good, true, MySession));
                    KmhJoinTicket parsed = KmhJoinTicket.Parse(wire);
                    bool noId = wire["discord_id"] == null && wire["discord_username"] == null;
                    bool ok = KmhJoinTicketVerifier.Verify(parsed, myId, now, MySession) == TicketResult.Ok
                           && parsed.Version == KmhJoinTicket.Version2 && parsed.DiscordLinked && parsed.SessionNonce == MySession && noId;
                    return (ok, $"version={parsed.Version} linked={parsed.DiscordLinked} session={parsed.SessionNonce} carriesNoId={noId}");
                });

                Check("Global: a v2 ticket's fields cannot be edited, neither ticket version verifies as the other, and a bad nonce is malformed", () =>
                {
                    KmhJoinTicketVerifier.ResetForTest();
                    KmhJoinTicket flipped = makeV2(myId, good, false, MySession);
                    flipped.DiscordLinked = true;
                    KmhJoinTicket moved = makeV2(myId, good, true, MySession);
                    moved.SessionNonce = "ffffffffffffffffffffffffffffffff";
                    KmhJoinTicket downgraded = makeV2(myId, good, false, MySession);
                    downgraded.Version = 1; downgraded.SessionNonce = "";
                    KmhJoinTicket upgraded = make(myId, good);
                    upgraded.Version = KmhJoinTicket.Version2; upgraded.SessionNonce = MySession;
                    KmhJoinTicket garbage = makeV2(myId, good, true, "short");
                    TicketResult f = KmhJoinTicketVerifier.Verify(flipped, myId, now, MySession),
                                 m = KmhJoinTicketVerifier.Verify(moved, myId, now, moved.SessionNonce),
                                 d = KmhJoinTicketVerifier.Verify(downgraded, myId, now, MySession),
                                 u = KmhJoinTicketVerifier.Verify(upgraded, myId, now, MySession),
                                 g = KmhJoinTicketVerifier.Verify(garbage, myId, now, "short");
                    bool ok = f == TicketResult.BadSignature && m == TicketResult.BadSignature && d == TicketResult.BadSignature
                           && u == TicketResult.BadSignature && g == TicketResult.Malformed;
                    return (ok, $"linkedFlipped={f} nonceEdited={m} v2ReadAsV1={d} v1ReadAsV2={u} shortNonce={g}");
                });

                Check("Global: a v2 ticket asked for in another session is refused, and the refusal does not spend its nonce", () =>
                {
                    KmhJoinTicketVerifier.ResetForTest();
                    KmhJoinTicket t = makeV2(myId, good, true, MySession);
                    TicketResult other = KmhJoinTicketVerifier.Verify(t, myId, now, "0000000000000000aaaaaaaaaaaaaaaa");
                    TicketResult none = KmhJoinTicketVerifier.Verify(t, myId, now, "");
                    TicketResult own = KmhJoinTicketVerifier.Verify(t, myId, now, MySession);
                    TicketResult v1 = KmhJoinTicketVerifier.Verify(make(myId, good), myId, now, "");
                    bool ok = other == TicketResult.WrongSession && none == TicketResult.WrongSession && own == TicketResult.Ok && v1 == TicketResult.Ok
                           && KmhIlReader.CallsMadeBy("KMHServerAddon.SubProtocol.KmhHandshakeHandler", "SendHelloTo").Contains("SessionNonceFor")
                           && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Global.KmhJoinTicketHandler", "Handle").Contains("SessionNonceIfSent");
                    return (ok, $"otherSession={other} noSessionNonce={none} ownSession={own} v1={v1}");
                });

                Check("Global: a forged, edited, expired, foreign, other-session or replayed v2 ticket changes nothing; only a good one is offered", () =>
                {
                    var hadOut = KmhRouter.OutboundForTest;
                    var hadDiscord = Features.Discord.DiscordBridge.Config;
                    // Offers are made only where Discord is on; nothing here connects the bot.
                    var discordOn = new Features.Discord.DiscordConfig();
                    discordOn.Bot.Token = "selftest-token-not-real";
                    Features.Discord.DiscordBridge.SetConfigForTest(discordOn);
                    var offers = new List<string>();
                    KmhRouter.OutboundForTest = (cl, kind, data) => { if (kind == KmhProtocol.Kind.DiscordGlobalOffer) offers.Add(kind); };
                    var sessions = new List<ServerClient>();
                    ServerClient Session(string user)
                    {
                        var c = new ServerClient(null, null, createListener: false);
                        c.GetData<UserFile>(new UserFile { Username = user });
                        sessions.Add(c);
                        return c;
                    }
                    const string UserA = "selftest_v2a", UserB = "selftest_v2b";
                    try
                    {
                        KmhJoinTicketVerifier.ResetForTest();
                        using ECDsa impostor = KmhGlobalSigning.CreateKey();
                        var leaked = new List<string>();
                        foreach (string what in new[] { "forged", "edited", "expired", "foreign", "other session" })
                        {
                            ServerClient s = Session(UserA);
                            string mine = KmhVerifiedPlayers.SessionNonceFor(s);
                            KmhJoinTicket t = what == "expired" ? makeV2(myId, now.AddSeconds(-1).ToUnixTimeSeconds(), true, mine)
                                            : what == "foreign" ? makeV2(new string('c', 32), good, true, mine)
                                            : what == "other session" ? makeV2(myId, good, true, "0000000000000000aaaaaaaaaaaaaaaa")
                                            : makeV2(myId, good, false, mine);
                            if (what == "forged") { t.DiscordLinked = true; t.Signature = KmhGlobalSigning.Sign(impostor, t.Canonical()); }
                            if (what == "edited") t.DiscordLinked = true;
                            KmhJoinTicketHandler.Handle(s, Json(t), "", myId, now);
                            if (Features.LinkedAccounts.LinkedAccountsStore.GlobalLinkFor(UserA) != null || offers.Count > 0
                                || KmhVerifiedPlayers.IdFor(s).Length > 0) leaked.Add(what);
                        }
                        ServerClient a = Session(UserA);
                        KmhJoinTicket real = makeV2(myId, good, true, KmhVerifiedPlayers.SessionNonceFor(a));
                        KmhJoinTicketHandler.Handle(a, Json(real), "", myId, now);
                        bool goodLands = KmhVerifiedPlayers.IdFor(a) == real.PlayerGlobalId && offers.Count == 1
                                      && Features.LinkedAccounts.LinkedAccountsStore.GlobalLinkFor(UserA) == null;
                        ServerClient replay = Session(UserB);
                        KmhVerifiedPlayers.SessionNonceFor(replay);
                        KmhJoinTicketHandler.Handle(replay, Json(real), "", myId, now);
                        if (Features.LinkedAccounts.LinkedAccountsStore.GlobalLinkFor(UserB) != null || offers.Count != 1
                            || KmhVerifiedPlayers.IdFor(replay).Length > 0) leaked.Add("replayed");
                        bool ok = leaked.Count == 0 && goodLands;
                        return (ok, $"changed something: [{string.Join(",", leaked)}]; the good ticket verified and drew one offer, storing nothing: {goodLands}");
                    }
                    finally
                    {
                        KmhRouter.OutboundForTest = hadOut;
                        Features.Discord.DiscordBridge.SetConfigForTest(hadDiscord);
                        foreach (ServerClient s in sessions) { KmhVerifiedPlayers.Forget(s); Features.LinkedAccounts.DiscordIdentity.Forget(s); }
                        Features.LinkedAccounts.LinkedAccountsStore.SetGlobalLink(UserA, null);
                        Features.LinkedAccounts.LinkedAccountsStore.SetGlobalLink(UserB, null);
                    }
                });

                Check("Global: a swapped directory key is refused, never silently adopted", () =>
                {
                    using ECDsa other = KmhGlobalSigning.CreateKey();
                    string otherPub = KmhGlobalSigning.ExportPublicKey(other);
                    bool adopted = AdoptKey(otherPub);
                    return (!adopted && KmhDirectoryKey.Fingerprint == KmhGlobalSigning.Fingerprint(pub),
                            "pinned key held");
                });

                Check("Global: a ticket naming a rotated key is refused and the owner is told once, not on every join", () =>
                {
                    KmhJoinTicketVerifier.ResetForTest();
                    using ECDsa rotated = KmhGlobalSigning.CreateKey();
                    string rotatedFp = KmhGlobalSigning.Fingerprint(KmhGlobalSigning.ExportPublicKey(rotated));
                    KmhJoinTicket t = make(myId, good);
                    t.KeyFingerprint = rotatedFp;
                    t.Signature = KmhGlobalSigning.Sign(rotated, t.Canonical());
                    bool refused = KmhJoinTicketVerifier.Verify(t, myId, now) == TicketResult.BadSignature;
                    bool toldAlready = !KmhDirectoryKey.NoteForeignKey(rotatedFp);
                    bool pinned = KmhDirectoryKey.Fingerprint == KmhGlobalSigning.Fingerprint(pub);
                    return (refused && toldAlready && pinned, $"refused={refused} toldOnce={toldAlready} pinHeld={pinned}");
                });

                // A pin must not survive a directory move: real tickets would fail and the old key would still sign.
                Check("Global: a key pinned from one directory is not trusted after moving to another", () =>
                {
                    GlobalConfig had = GlobalConfig.Current;
                    try
                    {
                        GlobalConfig.ApplyForTest(GlobalConfig.ClampForTest(new GlobalConfig { BaseUrl = "https://preview.example" }));
                        bool forgot = !KmhDirectoryKey.Known && KmhJoinTicketVerifier.Verify(make(myId, good), myId, now) == TicketResult.NoKey;
                        using ECDsa moved = KmhGlobalSigning.CreateKey();
                        string movedPub = KmhGlobalSigning.ExportPublicKey(moved);
                        bool adopted = AdoptKey(movedPub);
                        bool pinnedThere = adopted && KmhDirectoryKey.Fingerprint == KmhGlobalSigning.Fingerprint(movedPub);
                        GlobalConfig.ApplyForTest(had);
                        bool notBack = !KmhDirectoryKey.Known;
                        return (forgot && pinnedThere && notBack, $"oldPinForgotten={forgot} newDirectoryPinned={pinnedThere} notTrustedBackHome={notBack}");
                    }
                    finally
                    {
                        GlobalConfig.ApplyForTest(had);
                        KmhDirectoryKey.ResetForTest();
                        AdoptKey(pub);
                    }
                });

                Check("Global: a key whose fingerprint does not match itself is refused", () =>
                {
                    KmhDirectoryKey.ResetForTest();
                    bool adopted = KmhDirectoryKey.Adopt(Newtonsoft.Json.Linq.JObject.FromObject(new
                    {
                        algorithm = "ES256", public_key = pub, fingerprint = new string('f', 64),
                    }));
                    return (!adopted && !KmhDirectoryKey.Known, "mismatched label refused");
                });

                // Without a pinned key nothing can be verified, and "unverified" must never read as "fine".
                Check("Global: with no directory key a ticket is unverified rather than accepted", () =>
                {
                    KmhDirectoryKey.ResetForTest();
                    KmhJoinTicketVerifier.ResetForTest();
                    return (KmhJoinTicketVerifier.Verify(make(myId, good), myId, now) == TicketResult.NoKey, "");
                });

                KmhDirectoryKey.ResetForTest();
                KmhJoinTicketVerifier.ResetForTest();
            }

            // Only an array replaces the held ban list; anything else keeps it, or a quiet Global would re-admit every ban.
            Check("Global: a heartbeat without a ban list does not clear the one held", () =>
            {
                KmhNetworkBans.ResetForTest();
                KmhNetworkBans.OnHeartbeatResponse(Newtonsoft.Json.Linq.JArray.FromObject(new[]
                {
                    new { user_id = new string('b', 32), steam_id64 = 76561198000000123L, reason = "raiding", until = 0 },
                }));
                int held = KmhNetworkBans.Count;

                KmhNetworkBans.OnHeartbeatResponse(null);
                bool kept = KmhNetworkBans.Count == held;
                bool found = KmhNetworkBans.Find(new string('b', 32), DateTimeOffset.UtcNow.ToUnixTimeSeconds()) != null;
                KmhNetworkBans.ResetForTest();
                return (held == 1 && kept && found, $"held={held} kept={kept} found={found}");
            });

            Check("Global: an explicit null ban list clears the one held, while an absent one keeps it", () =>
            {
                KmhNetworkBans.ResetForTest();
                KmhNetworkBans.OnHeartbeatResponse(Newtonsoft.Json.Linq.JArray.FromObject(new[]
                {
                    new { user_id = new string('c', 32), steam_id64 = 76561198000000124L, reason = "raiding", until = 0 },
                }));
                Newtonsoft.Json.Linq.JObject body = Newtonsoft.Json.Linq.JObject.Parse("{\"banned_accounts\":null}");
                KmhNetworkBans.OnHeartbeatResponse(Newtonsoft.Json.Linq.JObject.Parse("{}")["banned_accounts"]);
                int afterAbsent = KmhNetworkBans.Count;
                KmhNetworkBans.OnHeartbeatResponse(body["banned_accounts"]);
                int afterNull = KmhNetworkBans.Count;
                bool lifted = KmhNetworkBans.Find(new string('c', 32), DateTimeOffset.UtcNow.ToUnixTimeSeconds()) == null;
                KmhNetworkBans.ResetForTest();
                return (afterAbsent == 1 && afterNull == 0 && lifted, $"afterAbsent={afterAbsent} afterNull={afterNull} lifted={lifted}");
            });

            Check("Global: a lapsed network ban listed first does not hide a later active one for the same player", () =>
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                string who = new string('d', 32);
                KmhNetworkBans.ResetForTest();
                KmhNetworkBans.OnHeartbeatResponse(Newtonsoft.Json.Linq.JArray.FromObject(new[]
                {
                    new { user_id = who, steam_id64 = 76561198000000125L, reason = "old", until = now - 3600 },
                    new { user_id = who, steam_id64 = 76561198000000125L, reason = "again", until = now + 3600 },
                }));
                string reason = KmhNetworkBans.Find(who, now)?.Reason;
                KmhNetworkBans.ResetForTest();
                return (reason == "again", $"found '{reason ?? "nothing - A BANNED PLAYER WOULD BE ADMITTED"}'");
            });

            Check("Global: a network ban with an expiry stops applying once it passes", () =>
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                KmhNetworkBans.ResetForTest();
                KmhNetworkBans.OnHeartbeatResponse(Newtonsoft.Json.Linq.JArray.FromObject(new[]
                {
                    new { user_id = new string('e', 32), steam_id64 = 0L, reason = "cooling off", until = now + 60 },
                }));
                bool live = KmhNetworkBans.Find(new string('e', 32), now) != null;
                bool gone = KmhNetworkBans.Find(new string('e', 32), now + 120) == null;
                KmhNetworkBans.ResetForTest();
                return (live && gone, $"live={live} gone={gone}");
            });

            return r;
        }

        private static bool AdoptKey(string publicKey) => KmhDirectoryKey.Adopt(Newtonsoft.Json.Linq.JObject.FromObject(new
        {
            algorithm = "ES256", public_key = publicKey, fingerprint = KmhGlobalSigning.Fingerprint(publicKey),
        }));

        private static string Hex(byte[] bytes)
        {
            StringBuilder sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) sb.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
