using System;
using System.Collections.Generic;
using KMHServerAddon.Features.Mods;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Maintenance
{
    // RWT's server never runs RimWorld: Mods.json RimWorldVersion states it, and RWT 26.10.20.1 and later admit only 1.7.
    internal static class KmhGameVersionSelfTest
    {
        public static List<(string, bool, string)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe) => Diagnostics.KmhSelfTestResult.Check(r, name, probe);

            Check("Game version: a server that says nothing is the version its RWT admits - 1.7 from 26.10.20.1, 1.6 before", () =>
            {
                string expected = ModPolicyConfig.DefaultFor(ModPolicyConfig.RunningRwtVersion());
                var fresh = new ModPolicyConfig();
                var old = Newtonsoft.Json.JsonConvert.DeserializeObject<ModPolicyConfig>(
                    "{\"SchemaVersion\":1,\"ExpansionsOptional\":false,\"Optional\":[],\"Required\":[]}");
                bool ok = fresh.RimWorldVersion == expected && fresh.GameVersion == expected && old.RimWorldVersion == expected
                       && ModPolicyConfig.DefaultFor("26.10.20.1") == "1.7" && ModPolicyConfig.DefaultFor("26.10.15.1") == "1.6"
                       && ModPolicyConfig.DefaultFor("") == "1.6" && ModPolicyConfig.DefaultFor("1.0.0+5f6851fe") == "1.6";
                return (ok, $"RWT '{ModPolicyConfig.RunningRwtVersion()}': fresh={fresh.RimWorldVersion} old file={old.RimWorldVersion}");
            });

            // I-168c: a 1.7 left on a 1.6 RWT (it parses as below 26.10.20.1) is read as 1.6; an unknown RWT keeps what was stated.
            Check("Game version: a setting RWT does not admit is read as RWT's version, since it would refuse every player", () =>
            {
                bool ok = ModPolicyConfig.GameVersionFor("1.6", "26.10.20.1") == "1.7" && ModPolicyConfig.GameVersionFor("", "26.10.20.1") == "1.7"
                       && ModPolicyConfig.GameVersionFor("1.6", "26.10.20.1_(1)") == "1.7" && ModPolicyConfig.GameVersionFor("1.6", "26.11.1.1") == "1.7"
                       && ModPolicyConfig.GameVersionFor("1.6", "27.1.1.1") == "1.7" && ModPolicyConfig.GameVersionFor("1.8", "26.10.20.1") == "1.8"
                       && ModPolicyConfig.GameVersionFor("1.6", "26.10.20.0") == "1.6" && ModPolicyConfig.GameVersionFor("1.6", "26.10.15.1") == "1.6"
                       && ModPolicyConfig.GameVersionFor("1.6", "26.9.99.99") == "1.6" && ModPolicyConfig.GameVersionFor("1.7", "26.10.15.1") == "1.6"
                       && ModPolicyConfig.GameVersionFor("1.7", "") == "1.7" && ModPolicyConfig.GameVersionFor("1.7", "1.0.0+5f6851fe") == "1.7"
                       && ModPolicyConfig.GameVersionFor("1.6", "") == "1.6" && ModPolicyConfig.GameVersionFor("1.6", "1.0.0+5f6851fe") == "1.6";
                return (ok, $"'1.6' on RWT 26.10.20.1 -> {ModPolicyConfig.GameVersionFor("1.6", "26.10.20.1")}");
            });

            Check("Game version: on RWT 26.10.20.1 a new or stale Mods.json serves 1.7 and the listing says so; on 26.10.15.1 it stays 1.6", () =>
            {
                ModPolicyConfig cfg = ModPolicyConfig.Current;
                string was = cfg.RimWorldVersion;
                try
                {
                    ModPolicyConfig.RwtVersionForTest = "26.10.20.1";
                    cfg.RimWorldVersion = "1.6";
                    string fresh17 = new ModPolicyConfig().RimWorldVersion, stale17 = cfg.GameVersion;
                    string listed17 = Features.Global.GlobalStatusProbe.RimWorldVersion();
                    ModPolicyConfig.RwtVersionForTest = "26.10.15.1";
                    string fresh16 = new ModPolicyConfig().RimWorldVersion, stale16 = cfg.GameVersion;
                    bool ok = fresh17 == "1.7" && stale17 == "1.7" && listed17 == "1.7" && fresh16 == "1.6" && stale16 == "1.6";
                    return (ok, $"26.10.20.1: new {fresh17}, stale 1.6 -> {stale17}, listed {listed17}; 26.10.15.1: new {fresh16}, stale {stale16}");
                }
                finally { ModPolicyConfig.RwtVersionForTest = null; cfg.RimWorldVersion = was; }
            });

            Check("Game version: the owner's value is read as major.minor, and a value that is not a version is the default", () =>
            {
                bool ok = ModPolicyConfig.GameVersionOf("1.7") == "1.7" && ModPolicyConfig.GameVersionOf("1.7.4976 rev1043") == "1.7"
                       && ModPolicyConfig.GameVersionOf(" 1.10 ") == "1.10" && ModPolicyConfig.GameVersionOf("1.6") == "1.6"
                       && ModPolicyConfig.GameVersionOf("") == "1.6" && ModPolicyConfig.GameVersionOf(null) == "1.6"
                       && ModPolicyConfig.GameVersionOf("latest") == "1.6" && ModPolicyConfig.GameVersionOf("17") == "1.6"
                       && ModPolicyConfig.GameVersionOf("1.700000") == "1.6";
                return (ok, $"'1.7.4976 rev1043'->{ModPolicyConfig.GameVersionOf("1.7.4976 rev1043")} 'latest'->{ModPolicyConfig.GameVersionOf("latest")}");
            });

            Check("Handshake: a client on another RimWorld version is refused; the same version or none at all is not", () =>
            {
                bool ok = KmhHandshakeHandler.GameVersionDiffers("1.7.4976 rev1043", "1.6")
                       && KmhHandshakeHandler.GameVersionDiffers("1.6.4871 rev591", "1.7")
                       && !KmhHandshakeHandler.GameVersionDiffers("1.6.4871 rev591", "1.6")
                       && !KmhHandshakeHandler.GameVersionDiffers("1.7", "1.7")
                       && !KmhHandshakeHandler.GameVersionDiffers(null, "1.6")
                       && !KmhHandshakeHandler.GameVersionDiffers("", "1.6")
                       && !KmhHandshakeHandler.GameVersionDiffers("<b>1.7</b>", "1.6");
                return (ok, "");
            });

            Check("Older clients: a KMH that states no version is a 1.6 client - kept by a 1.6 server, refused by any other", () =>
            {
                bool ok = !KmhHandshakeHandler.RefusesGame(null, "1.6") && !KmhHandshakeHandler.RefusesGame("", "1.6")
                       && KmhHandshakeHandler.RefusesGame(null, "1.7") && KmhHandshakeHandler.RefusesGame("", "1.7")
                       && KmhHandshakeHandler.RefusesGame("<b>x</b>", "1.7") && !KmhHandshakeHandler.RefusesGame("<b>x</b>", "1.6")
                       && KmhHandshakeHandler.StatedOrPresumed(null) == "1.6"
                       && KmhHandshakeHandler.StatedOrPresumed("1.7.4976 rev1043") == "1.7.4976 rev1043";
                return (ok, "");
            });

            Check("Older clients: a stated version is judged both ways, and a supported 1.6 client is never refused", () =>
            {
                bool ok = KmhHandshakeHandler.RefusesGame("1.7.4976 rev1043", "1.6") && KmhHandshakeHandler.RefusesGame("1.6.4871 rev591", "1.7")
                       && !KmhHandshakeHandler.RefusesGame("1.6.4871 rev591", "1.6") && !KmhHandshakeHandler.RefusesGame("1.6.4633", "1.6")
                       && !KmhHandshakeHandler.RefusesGame("1.7.4976 rev1043", "1.7");
                return (ok, "");
            });

            // v1.3.1.2 and v1.3.1.1 send the same hello ack and no build; v1.4.0 is the first client to report one.
            Check("Client build: a reported build is judged by its release, and one that reports none counts as v1.3.1.2 and is logged so", () =>
            {
                bool ok = KmhHandshakeHandler.ClientIsOutdated("", "1.4.0") && KmhHandshakeHandler.ClientIsOutdated(null, "1.4.0")
                       && !KmhHandshakeHandler.ClientIsOutdated("", "1.3.1.2") && KmhHandshakeHandler.ClientIsOutdated("", "1.3.1.3")
                       && KmhHandshakeHandler.ClientIsOutdated("1.3.1.1+rel-285", "1.3.1.2")
                       && !KmhHandshakeHandler.ClientIsOutdated("1.3.1.2+rel-286", "1.3.1.2")
                       && !KmhHandshakeHandler.ClientIsOutdated("1.4.0+rel-286", "1.4.0") && KmhHandshakeHandler.ClientIsOutdated("1.4.0+rel-286", "1.4.1")
                       && !KmhHandshakeHandler.ClientIsOutdated("1.3.2+rel-300", "1.3.1.2")
                       && !KmhHandshakeHandler.ClientIsOutdated("1.3.1", "1.3.1.0") && KmhHandshakeHandler.ClientIsOutdated("1.3.1", "1.3.1.1")
                       && KmhHandshakeHandler.ClientIsOutdated("1.2.9.9", "1.3")
                       && !KmhHandshakeHandler.ClientIsOutdated("rel-279", "1.3.1.2") && !KmhHandshakeHandler.ClientIsOutdated("1.3.1.0", "");
                string none = KmhHandshakeHandler.BuildForLog(""), named = KmhHandshakeHandler.BuildForLog("1.4.0+rel-286");
                bool logged = none == "no build reported, so v1.3.1.2 or older" && named == "1.4.0+rel-286";
                return (ok && logged, $"unreported vs 1.4.0 -> {KmhHandshakeHandler.ClientIsOutdated("", "1.4.0")}, vs 1.3.1.2 -> {KmhHandshakeHandler.ClientIsOutdated("", "1.3.1.2")}; logged as '{none}' / '{named}'");
            });

            // Mutation: RefusesRelease returns false.
            Check("Client release: an ack from an older release is refused at admission; the same or newer, or an unreadable one, is not", () =>
            {
                KmhHandshakeHandler.ReleaseForTest = "1.4.0.1";
                try
                {
                    bool old = KmhHandshakeHandler.RefusesRelease("1.4.0+rel-293");
                    bool same = KmhHandshakeHandler.RefusesRelease("1.4.0.1+rel-308"), newer = KmhHandshakeHandler.RefusesRelease("1.4.0.2");
                    bool empty = KmhHandshakeHandler.RefusesRelease(""), junk = KmhHandshakeHandler.RefusesRelease("rel-279");
                    return (old && !same && !newer && !empty && !junk, $"old={old} same={same} newer={newer} empty={empty} junk={junk}");
                }
                finally { KmhHandshakeHandler.ReleaseForTest = null; }
            });

            Check("Client build: only version characters of what a client reports reach the log, and only 40 of them", () =>
            {
                string Read(object data) => KmhHandshakeHandler.ReportedBuild(KmhEnvelope.ParseForTest(data));
                string marked = Read(new { client_build = "1.3.1.2+rel-286\n<b>x</b>" });
                string longOne = Read(new { client_build = new string('1', 100) });
                string none = Read(new { v = 3 });
                bool ok = marked == "1.3.1.2+rel-286bxb" && longOne.Length == 40 && none == "";
                return (ok, $"marked='{marked}' long={longOne.Length} none='{none}'");
            });

            Check("Client build: one that reports none gets one update letter once admitted - never while held, never when current", () =>
            {
                var sent = new List<(ServerClient client, string kind, object data)>();
                var hadOut = KmhRouter.OutboundForTest;
                try
                {
                    KmhRouter.OutboundForTest = (c, k, d) => sent.Add((c, k, d));
                    ServerClient a = KmhSecurityMinorSelfTest.Client("selftest_upd_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    ServerClient b = KmhSecurityMinorSelfTest.Client("selftest_upd_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    bool whileHeld = KmhHandshakeHandler.TellToUpdateForTest(a, true, "9.9.9");
                    bool admitted  = KmhHandshakeHandler.TellToUpdateForTest(a, false, "9.9.9");
                    bool again     = KmhHandshakeHandler.TellToUpdateForTest(a, false, "9.9.9");
                    bool current   = KmhHandshakeHandler.TellToUpdateForTest(b, false, KmhHandshakeHandler.LastUnreportedClient);
                    var letters = sent.FindAll(s => s.kind == KmhProtocol.Kind.NotifyQueued);
                    var batch = letters.Count == 1 ? letters[0].data as Features.Notifications.Dto.NotificationBatch : null;
                    var n = batch?.Notifications.Count == 1 ? batch.Notifications[0] : null;
                    bool ok = !whileHeld && admitted && !again && !current && letters.Count == 1 && letters[0].client == a
                           && n != null && string.IsNullOrEmpty(n.Id) && n.Tone == "negative" && n.Body.Contains("v9.9.9 or newer");
                    return (ok, $"held={whileHeld} admitted={admitted} again={again} current={current} letters={letters.Count}");
                }
                finally { KmhRouter.OutboundForTest = hadOut; }
            });

            Check("Client build: the hello ack carries it - an admitted client that reports none is told, one that reports a current build is not", () =>
            {
                var sent = new List<(ServerClient client, string kind, object data)>();
                var hadOut = KmhRouter.OutboundForTest;
                try
                {
                    KmhRouter.OutboundForTest = (c, k, d) => sent.Add((c, k, d));
                    KmhHandshakeHandler.ReleaseForTest = "9.9.9";
                    ServerClient old = KmhSecurityMinorSelfTest.Client("selftest_upd_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    ServerClient cur = KmhSecurityMinorSelfTest.Client("selftest_upd_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    Features.Enforcement.EnforcementAdmission.AdmitUnheldForTest(old);
                    Features.Enforcement.EnforcementAdmission.AdmitUnheldForTest(cur);
                    string game = Features.Global.GlobalStatusProbe.RimWorldVersion();
                    KmhEnvelope unreported = KmhEnvelope.ParseForTest(new { v = KmhProtocol.CurrentVersion, rimworld = game });
                    KmhEnvelope reported = KmhEnvelope.ParseForTest(new { v = KmhProtocol.CurrentVersion, rimworld = game, client_build = "9.9.9+rel-999" });
                    unreported.Kind = reported.Kind = KmhProtocol.Kind.HelloAck;
                    KmhHandshakeHandler.HelloAckForTest(old, unreported);
                    KmhHandshakeHandler.HelloAckForTest(old, unreported);
                    KmhHandshakeHandler.HelloAckForTest(cur, reported);
                    int Told(ServerClient c) => sent.FindAll(s => s.client == c && s.kind == KmhProtocol.Kind.NotifyQueued
                        && (s.data as Features.Notifications.Dto.NotificationBatch)?.Notifications.Exists(x => x.Title == "Update Colony Nexus") == true).Count;
                    int hellos = sent.FindAll(s => s.client == old && s.kind == KmhProtocol.Kind.Hello).Count;
                    bool ok = Told(old) == 1 && Told(cur) == 0 && KmhHandshakeHandler.IsCompatible(old) && KmhHandshakeHandler.IsCompatible(cur);
                    return (ok, $"unreported told {Told(old)}x over two acks, current told {Told(cur)}x, hellos to old={hellos}");
                }
                finally { KmhRouter.OutboundForTest = hadOut; KmhHandshakeHandler.ReleaseForTest = null; }
            });

            Check("Client build: every hello names the client release, so a newer client's own check has something to compare", () =>
            {
                var sent = new List<(ServerClient client, string kind, object data)>();
                var hadOut = KmhRouter.OutboundForTest;
                try
                {
                    KmhRouter.OutboundForTest = (c, k, d) => sent.Add((c, k, d));
                    ServerClient c1 = KmhSecurityMinorSelfTest.Client("selftest_upd_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    Features.Enforcement.EnforcementAdmission.AdmitUnheldForTest(c1);
                    KmhHandshakeHandler.SendHelloTo(c1);
                    var hello = sent.Find(s => s.kind == KmhProtocol.Kind.Hello);
                    string named = hello.data == null ? null : (string)Newtonsoft.Json.Linq.JObject.FromObject(hello.data)["client_release"];
                    return (named == KmhVersion.Client, $"client_release='{named}', KmhVersion.Client='{KmhVersion.Client}'");
                }
                finally { KmhRouter.OutboundForTest = hadOut; }
            });

            Check("Client build: an older build of this release is refused; this build, newer builds and other releases are not", () =>
            {
                try
                {
                    KmhHandshakeHandler.ReleaseForTest = "1.4.0.1";
                    int cb = KmhVersion.ClientBuild;
                    bool refused = KmhHandshakeHandler.RefusesBuild($"1.4.0.1+rel-{cb - 1}") && KmhHandshakeHandler.RefusesBuild("1.4.0.1")
                                && KmhHandshakeHandler.RefusesBuild("1.4.0.1+rel-1");
                    bool admitted = !KmhHandshakeHandler.RefusesBuild($"1.4.0.1+rel-{cb}") && !KmhHandshakeHandler.RefusesBuild($"1.4.0.1+rel-{cb + 1}")
                                 && !KmhHandshakeHandler.RefusesBuild("1.4.0.2+rel-1") && !KmhHandshakeHandler.RefusesBuild("1.4.0+rel-293")
                                 && !KmhHandshakeHandler.RefusesBuild("") && !KmhHandshakeHandler.RefusesBuild("rel-999");
                    return (refused && admitted, $"refused {refused}, admitted {admitted} (client build rel-{cb})");
                }
                finally { KmhHandshakeHandler.ReleaseForTest = null; }
            });

            Check("Client build: a refused build is told why in English, German and Spanish within 200 characters and never served; this build is served", () =>
            {
                var sent = new List<(ServerClient client, string kind, object data)>();
                var hadOut = KmhRouter.OutboundForTest;
                try
                {
                    KmhRouter.OutboundForTest = (c, k, d) => sent.Add((c, k, d));
                    KmhHandshakeHandler.ReleaseForTest = "1.4.0.1";
                    ServerClient old = KmhSecurityMinorSelfTest.Client("selftest_bld_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    ServerClient cur = KmhSecurityMinorSelfTest.Client("selftest_bld_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    Features.Enforcement.EnforcementAdmission.AdmitUnheldForTest(old);
                    Features.Enforcement.EnforcementAdmission.AdmitUnheldForTest(cur);
                    string game = Features.Global.GlobalStatusProbe.RimWorldVersion();
                    KmhEnvelope Ack(string build) { var e = KmhEnvelope.ParseForTest(new { v = KmhProtocol.CurrentVersion, rimworld = game, client_build = build }); e.Kind = KmhProtocol.Kind.HelloAck; return e; }
                    KmhHandshakeHandler.HelloAckForTest(old, Ack($"1.4.0.1+rel-{KmhVersion.ClientBuild - 1}"));
                    KmhHandshakeHandler.HelloAckForTest(cur, Ack($"1.4.0.1+rel-{KmhVersion.ClientBuild}"));
                    var told = sent.FindAll(x => x.kind == KmhProtocol.Kind.JoinVerified);
                    var why = told.Count == 1 && told[0].client == old ? Newtonsoft.Json.Linq.JObject.FromObject(told[0].data) : null;
                    string reason = (string)why?["reason"] ?? "";
                    string need = KmhHandshakeHandler.NeededBuild;
                    bool words = reason == KmhHandshakeHandler.OldBuildReason(need) && reason.Length <= 200
                              && reason.Contains("restart RimWorld") && reason.Contains("neu starten") && reason.Contains("reinicia RimWorld")
                              && reason.Split(new[] { need }, StringSplitOptions.None).Length == 4;
                    bool ok = why != null && (bool?)why["refused"] == true && (bool?)why["ok"] == false && words
                           && !KmhHandshakeHandler.IsCompatible(old) && KmhHandshakeHandler.IsCompatible(cur);
                    return (ok, $"told {told.Count}, words {words} ({reason.Length} chars), old served {KmhHandshakeHandler.IsCompatible(old)}, current served {KmhHandshakeHandler.IsCompatible(cur)}");
                }
                finally { KmhRouter.OutboundForTest = hadOut; KmhHandshakeHandler.ReleaseForTest = null; }
            });

            Check("Listing: Global and every hello are told the exact build, release and tag, within the 32 characters Global shows", () =>
            {
                var sent = new List<(ServerClient client, string kind, object data)>();
                var hadOut = KmhRouter.OutboundForTest;
                try
                {
                    KmhRouter.OutboundForTest = (c, k, d) => sent.Add((c, k, d));
                    string listed = Features.Global.KmhGlobalRegistrar.BuildHeartbeat(DateTimeOffset.UtcNow).KmhVersion;
                    // A held connection gets the admission hello, an admitted one the full hello; both name the build.
                    ServerClient held = KmhSecurityMinorSelfTest.Client("selftest_bld_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    ServerClient full = KmhSecurityMinorSelfTest.Client("selftest_bld_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    Features.Enforcement.EnforcementAdmission.AdmitUnheldForTest(full);
                    KmhHandshakeHandler.SendHelloTo(held);
                    KmhHandshakeHandler.SendHelloTo(full);
                    string Told(ServerClient c)
                    {
                        var hello = sent.Find(x => x.client == c && x.kind == KmhProtocol.Kind.Hello);
                        return hello.data == null ? null : (string)Newtonsoft.Json.Linq.JObject.FromObject(hello.data)["server_build"];
                    }
                    string told = Told(held), toldFull = Told(full);
                    string want = KmhVersion.Display + "+" + KmhVersion.BuildTag;
                    bool ok = listed == want && told == want && toldFull == want && want.Length <= 32
                           && System.Text.RegularExpressions.Regex.IsMatch(want, @"^\d+(\.\d+){1,3}\+rel-\d+$");
                    return (ok, $"heartbeat '{listed}', held hello '{told}', full hello '{toldFull}', want '{want}'");
                }
                finally { KmhRouter.OutboundForTest = hadOut; }
            });

            Check("Listing: the version Global is told is the configured one, never a constant", () =>
            {
                // Set to something other than the default, or a hard-coded "1.6" would pass too.
                ModPolicyConfig cfg = ModPolicyConfig.Current;
                string was = cfg.RimWorldVersion;
                try
                {
                    // A 1.6 RWT serves 1.6 whatever is configured above it, so the pass-through value depends on the build.
                    bool only16 = ModPolicyConfig.GameVersionFor("1.7", ModPolicyConfig.RunningRwtVersion()) == "1.6";
                    string own = only16 ? "1.5" : "1.8";
                    cfg.RimWorldVersion = "1.7.4976 rev1043";
                    string listed = Features.Global.GlobalStatusProbe.RimWorldVersion();
                    cfg.RimWorldVersion = own;
                    string higher = Features.Global.GlobalStatusProbe.RimWorldVersion();
                    return (listed == (only16 ? "1.6" : "1.7") && higher == own,
                            $"RWT {ModPolicyConfig.RunningRwtVersion()}; configured '1.7.4976 rev1043' -> listed {listed}; '{own}' -> {higher}");
                }
                finally { cfg.RimWorldVersion = was; }
            });

            return r;
        }
    }
}
