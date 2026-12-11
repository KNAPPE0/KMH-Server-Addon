using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.SubProtocol
{
    internal static class KmhEnvelopeSelfTest
    {
        // A deliberate second implementation: it is the reference the real one is compared against, not dead code.
        private sealed class Ref
        {
            [JsonProperty("kind")] public string  Kind    { get; set; }
            [JsonProperty("v")]    public int     Version { get; set; }
            [JsonProperty("data")] public JObject Data    { get; set; }
        }

        private sealed class Sample
        {
            [JsonProperty("a_str")] public string    A { get; set; }
            [JsonProperty("b_num")] public long      B { get; set; }
            [JsonProperty("c_opt", NullValueHandling = NullValueHandling.Ignore)] public string C { get; set; }
            [JsonProperty("d_list")] public List<int> D { get; set; }
        }

        private sealed class TypedHolder
        {
            [JsonProperty("x")] public object X { get; set; }
        }

        private static string OldWay(string kind, object data, int version)
            => JsonConvert.SerializeObject(new Ref
            {
                Kind = kind, Version = version, Data = data == null ? new JObject() : JObject.FromObject(data)
            });

        private static string NewWay(string kind, object data, int version)
            => new KmhEnvelope(kind, data, version).Serialize();

        public static List<(string, bool, string)> Run()
        {
            var r = new List<(string, bool, string)>();

            var cases = new List<(string name, object data)>
            {
                ("null payload",        null),
                ("empty object",        new { }),
                ("notice shape",        new { level = "positive", text = "done" }),
                ("nested + specials",   new { a = new { b = 1L, c = true }, list = new[] { 1, 2, 3 }, s = "q\"u\neé" }),
                ("raw dictionary",      new Dictionary<string, int> { { "Steel", 5 }, { "Gold", 2 } }),
                ("dto attrs + null",    new Sample { A = "x", B = 99, C = null, D = new List<int> { 7, 8 } }),
                ("mixed primitives",    new { i = 42, big = 9999999999L, f = 3.5, neg = -7, on = true, off = false }),
            };

            foreach ((string name, object data) in cases)
            {
                string oldStr = OldWay("kmh.x", data, 2);
                string newStr = NewWay("kmh.x", data, 2);
                r.Add(($"Envelope byte-identical: {name}", oldStr == newStr, newStr == oldStr ? "" : $"NEW={newStr} OLD={oldStr}"));
            }

            string nullOut = NewWay("kmh.x", null, 2);
            r.Add(("Envelope null payload -> data:{}", nullOut.Contains("\"data\":{}"), nullOut));

            string sent = NewWay("kmh.note", new { level = "negative", n = 7 }, 2);
            KmhEnvelope parsed = KmhEnvelope.TryParse(sent);
            bool roundTrips = parsed != null && parsed.Kind == "kmh.note" && parsed.Version == 2
                              && parsed.GetString("level") == "negative" && parsed.GetInt("n") == 7;
            r.Add(("Envelope outbound round-trips through parse", roundTrips, sent));

            System.Func<JsonSerializerSettings> priorDefaults = JsonConvert.DefaultSettings;
            object built = null;
            KmhEnvelope typed = null;
            try
            {
                JsonConvert.DefaultSettings = () => new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.All };
                typed = KmhEnvelope.TryParse("{\"kind\":\"x\",\"data\":{\"x\":{\"$type\":\"System.Version, System.Private.CoreLib\",\"Major\":1,\"Minor\":2}}}");
                built = typed?.DataAs<TypedHolder>()?.X;
            }
            finally { JsonConvert.DefaultSettings = priorDefaults; }
            r.Add(("Envelope: a type name in client JSON is never honoured, whatever a process-wide setting says",
                   typed != null && built is JObject, built?.GetType().FullName ?? "nothing"));

            string nested = "{\"kind\":\"x\",\"data\":{\"a\":" + new string('[', 100) + new string(']', 100) + "}}";
            bool trailingRefused = KmhEnvelope.TryParse("{\"kind\":\"x\",\"data\":{}} trailing") == null;
            bool deepRefused = KmhEnvelope.TryParse(nested) == null;
            r.Add(("Envelope: trailing content and runaway nesting are refused, as before", trailingRefused && deepRefused,
                   $"trailing={trailingRefused} deep={deepRefused}"));

            r.Add(HashedReply());
            r.Add(RouterAnswersHeldCopy());
            r.Add(BoardsNameTheirContent());
            return r;
        }

        // Without it a broadcast leaves the client a copy it cannot name, and its next refresh downloads the board again.
        private static (string, bool, string) BoardsNameTheirContent()
        {
            const string name = "Router: a board names its content wherever it is sent (broadcast, push, shared send), and nothing else does";
            try
            {
                string[] boards = { KmhProtocol.Kind.MarketplaceSnapshot, KmhProtocol.Kind.AuctionSnapshot, KmhProtocol.Kind.ChatModeration,
                                    KmhProtocol.Kind.ColonistRoster, KmhProtocol.Kind.SeasonArchive, KmhProtocol.Kind.TreasurySnapshot };
                string[] others = { KmhProtocol.Kind.Notice, KmhProtocol.Kind.OpResult, KmhProtocol.Kind.ChatMessage, KmhProtocol.Kind.Unchanged,
                                    KmhProtocol.Kind.MarketplaceBuy, KmhProtocol.Kind.ColonistProfile };
                var wrong = new List<string>();
                foreach (string k in boards)
                    if (!KmhRouter.IsBoard(k) || string.IsNullOrEmpty(KmhRouter.FrameForTest(k, new { revision = 3L, x = 1 }).Hash)) wrong.Add(k + " unnamed");
                foreach (string k in others)
                    if (KmhRouter.IsBoard(k) || KmhRouter.FrameForTest(k, new { x = 1 }).Hash != null) wrong.Add(k + " named");
                // A board that throws while serializing must not throw out of the framing step that a broadcast loop calls.
                try { if (KmhRouter.FrameForTest(KmhProtocol.Kind.MarketplaceSnapshot, new ThrowingBoard()).Hash != null) wrong.Add("throwing board hashed"); }
                catch (System.Exception ex) { wrong.Add("throwing board escaped framing: " + ex.GetType().Name); }
                // Nor out of a reply to a client naming its copies, or a shared reply, which hash on their own path.
                var asker = new ServerClient(null, null, createListener: false);
                var hadOut = KmhRouter.OutboundForTest;
                try
                {
                    KmhRouter.OutboundForTest = (c, k, d) => { };
                    KmhRouter.AnsweringForTest(asker, Newtonsoft.Json.Linq.JObject.FromObject(new Dictionary<string, string> { [KmhProtocol.Kind.MarketplaceSnapshot] = "abc" }),
                        () => KmhRouter.SendTo(asker, KmhProtocol.Kind.MarketplaceSnapshot, new ThrowingBoard()));
                    new KmhRouter.SharedReply(KmhProtocol.Kind.MarketplaceSnapshot, new ThrowingBoard()).SendTo(asker);
                }
                catch (System.Exception ex) { wrong.Add("throwing board escaped a reply: " + ex.GetType().Name); }
                finally { KmhRouter.OutboundForTest = hadOut; }
                var unwired = new List<string>();
                foreach ((string method, int args) in new[] { ("SendToMany", -1), ("SendToReal", -1), ("BroadcastToVerified", -1), ("BroadcastToInterested", 3) })
                {
                    List<string> calls = args < 0 ? Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.SubProtocol.KmhRouter", method)
                                                  : Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.SubProtocol.KmhRouter", method, args);
                    if (!calls.Contains("Frame")) unwired.Add(method);
                }
                bool ok = wrong.Count == 0 && unwired.Count == 0;
                return (name, ok, (wrong.Count == 0 ? $"{boards.Length} boards named, {others.Length} other kinds not" : "wrong: " + string.Join(", ", wrong))
                                + (unwired.Count == 0 ? "; every send path frames through it" : "; not framing through it: " + string.Join(", ", unwired)));
            }
            catch (System.Exception ex) { return (name, false, "threw: " + ex.Message); }
        }

        private static (string, bool, string) HashedReply()
        {
            const string name = "Envelope: a hashed reply is sent as the very characters hashed; only a top-level revision, first or last, is left out";
            try
            {
                const string k = "kmh.selftest.snapshot";
                string H(object d) => KmhEnvelope.Hashed(k, d).Hash;
                KmhEnvelope lead = KmhEnvelope.Hashed(k, new { revision = 7L, rows = new[] { 1, 2 } });
                bool leadSkips = lead.Hash == H(new { revision = 8L, rows = new[] { 1, 2 } }) && lead.BoardRevision == 7;
                bool tailSkips = H(new { rows = new[] { 1, 2 }, revision = 7L }) == H(new { rows = new[] { 1, 2 }, revision = 90L })
                              && KmhEnvelope.Hashed(k, new { rows = 1, revision = 90L }).BoardRevision == 90;
                bool contentCounts = lead.Hash != H(new { revision = 7L, rows = new[] { 1, 3 } })
                                  && H(new { rows = new[] { 1, 2 }, revision = 7L }) != H(new { rows = new[] { 1, 4 }, revision = 7L });
                bool kindCounts = lead.Hash != KmhEnvelope.Hashed("kmh.selftest.other", new { revision = 7L, rows = new[] { 1, 2 } }).Hash;
                bool othersCount = H(new { a = new { revision = 5 }, b = 1 }) != H(new { a = new { revision = 6 }, b = 1 })
                                && KmhEnvelope.Hashed(k, new { a = new { revision = 5 } }).BoardRevision == null
                                && H(new { note = ",\"revision\":5" }) != H(new { note = ",\"revision\":6" })
                                && H(new { rows = 1, revision = "7" }) != H(new { rows = 1, revision = "8" })
                                && H(new { rows = 1 }) != H(new { rows = 2 }) && H(new { revisions = 1, rows = 1 }) != H(new { revisions = 2, rows = 1 });
                string wire = lead.Serialize();
                KmhEnvelope back = KmhEnvelope.TryParse(wire);
                bool carries = back != null && back.Hash == lead.Hash && Util.KmhJsonText.Of(back.Data) == lead.DataJsonForTest
                            && System.Text.Encoding.UTF8.GetString(lead.SerializeUtf8(0)) == wire;
                bool plainUnnamed = !new KmhEnvelope(k, new { revision = 7L }).Serialize().Contains("\"h\":");
                bool ok = leadSkips && tailSkips && contentCounts && kindCounts && othersCount && carries && plainUnnamed;
                return (name, ok, $"leading revision skipped={leadSkips} trailing={tailSkips}; content counts={contentCounts} kind counts={kindCounts}; "
                                + $"nested, quoted or string revisions count={othersCount}; wire carries the hashed data and h={carries}; unhashed has no h={plainUnnamed} ({wire})");
            }
            catch (System.Exception ex) { return (name, false, "threw: " + ex.Message); }
        }

        // Through the real router and handlers: a fresh revision per build (auctions) and a kept shared frame (marketplace).
        private static (string, bool, string) RouterAnswersHeldCopy()
        {
            const string name = "Router: a request naming the copy it holds is answered \"unchanged\" with this build's revision; any other is answered in full";
            var c = new ServerClient(null, null, createListener: false);
            c.GetData<UserFile>(new UserFile { Username = "kmh-st-held-" + System.Guid.NewGuid().ToString("N").Substring(0, 6) });
            Features.Enforcement.EnforcementAdmission.AdmitUnheldForTest(c);
            KmhHandshakeHandler.MarkCompatible(c);
            if (!KmhRouter.IsRegistered(KmhProtocol.Kind.AuctionRequest)) Features.Auctions.AuctionHandler.Register();
            if (!KmhRouter.IsRegistered(KmhProtocol.Kind.MarketplaceRequest)) Features.Marketplace.MarketplaceHandler.Register();
            var got = new List<(string Kind, JObject Data)>();
            string named = null;
            var hadOut = KmhRouter.OutboundForTest;
            var hadReply = KmhRouter.ReplyForTest;
            var enforcement = Features.Enforcement.EnforcementConfig.Current;
            bool hadEnforcement = enforcement.Enabled;
            try
            {
                enforcement.Enabled = false;
                KmhRouter.OutboundForTest = (cl, kind, data) => { if (ReferenceEquals(cl, c)) got.Add((kind, data == null ? new JObject() : JObject.FromObject(data))); };
                string namedElsewhere = null;
                KmhRouter.ReplyForTest = (cl, env, same) => { if (ReferenceEquals(cl, c)) named = env.Hash; else namedElsewhere = env.Hash; };
                (string Kind, JObject Data) Ask(string request, string replyKind, string haveKind, string have)
                {
                    got.Clear(); named = null;
                    var json = new JObject { ["kind"] = request, ["v"] = KmhProtocol.CurrentVersion, ["data"] = new JObject() };
                    if (have != null) json["have"] = new JObject { [haveKind] = have };
                    KmhRouter.HandleInbound(c, KmhEnvelope.TryParse(Util.KmhJsonText.Of(json)));
                    return got.Find(g => g.Kind == replyKind || g.Kind == KmhProtocol.Kind.Unchanged);
                }
                bool ok = true;
                var detail = new System.Text.StringBuilder();
                foreach ((string request, string reply) in new[] { (KmhProtocol.Kind.AuctionRequest, KmhProtocol.Kind.AuctionSnapshot),
                                                                   (KmhProtocol.Kind.MarketplaceRequest, KmhProtocol.Kind.MarketplaceSnapshot) })
                {
                    var first = Ask(request, reply, reply, "");
                    string h1 = named;
                    long rev1 = first.Data?["revision"]?.Value<long>() ?? -1;
                    var again = Ask(request, reply, reply, "00000000000000000000000000000000 " + h1);
                    long rev2 = again.Data?["revision"]?.Value<long>() ?? -1;
                    named = null;
                    KmhRouter.SendTo(c, reply, new { probe = 1 });
                    bool afterwardsPlain = named == null;
                    var bystander = new ServerClient(null, null, createListener: false);
                    bystander.GetData<UserFile>(new UserFile { Username = "kmh-st-by-" + System.Guid.NewGuid().ToString("N").Substring(0, 6) });
                    Features.Enforcement.EnforcementAdmission.AdmitUnheldForTest(bystander);
                    var held = new ServerClient(null, null, createListener: false);
                    held.GetData<UserFile>(new UserFile { Username = "kmh-st-hold-" + System.Guid.NewGuid().ToString("N").Substring(0, 6) });
                    namedElsewhere = null;
                    KmhRouter.AnsweringForTest(c, new JObject { [reply] = h1 }, () => KmhRouter.SendTo(bystander, reply, new { probe = 2 }));
                    bool othersPlain = namedElsewhere == null;
                    enforcement.Enabled = true;
                    KmhRouter.AnsweringForTest(held, new JObject { [reply] = h1 }, () => KmhRouter.SendTo(held, reply, new { probe = 3 }));
                    enforcement.Enabled = false;
                    bool heldPlain = namedElsewhere == null;
                    var plain = Ask(request, reply, reply, null);
                    bool plainUnnamed = named == null;
                    var stale = Ask(request, reply, reply, "00000000000000000000000000000000");
                    var other = Ask(request, reply, KmhProtocol.Kind.WantSnapshot, h1);
                    bool otherUnnamed = named == null;
                    bool board = first.Kind == reply && !string.IsNullOrEmpty(h1)
                              && again.Kind == KmhProtocol.Kind.Unchanged && (string)again.Data?["kind"] == reply && (string)again.Data?["h"] == h1 && rev2 >= rev1 && rev1 > 0
                              && plain.Kind == reply && plainUnnamed && stale.Kind == reply && other.Kind == reply && otherUnnamed
                              && afterwardsPlain && othersPlain && heldPlain;
                    ok &= board;
                    detail.Append($"{reply}: first={first.Kind ?? "none"} named {h1 ?? "nothing"} rev {rev1}; held copy named -> {again.Kind ?? "none"} rev {rev2}; "
                                + $"no have -> {plain.Kind ?? "none"} (unnamed {plainUnnamed}); stale -> {stale.Kind ?? "none"}; other kind named -> {other.Kind ?? "none"} (unnamed {otherUnnamed}); "
                                + $"plain after the request={afterwardsPlain}, to another client={othersPlain}, to a held one={heldPlain}. ");
                }
                return (name, ok, detail.ToString());
            }
            catch (System.Exception ex) { return (name, false, "threw: " + ex.Message); }
            finally
            {
                KmhRouter.OutboundForTest = hadOut;
                KmhRouter.ReplyForTest = hadReply;
                enforcement.Enabled = hadEnforcement;
            }
        }

        private sealed class ThrowingBoard
        {
            public long Revision => 1;
            public string Boom => throw new System.InvalidOperationException("selftest");
        }
    }
}
