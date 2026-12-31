using System.Collections.Generic;
using System.IO;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Maintenance
{
    // Boot and reload are separate code paths that must reach the same state, so the two are compared directly.
    internal static class KmhCommsStartupSelfTest
    {
        public static List<(string, bool, string)> Run()
        {
            var r = new List<(string, bool, string)>();

            // Reports when KMH-Data is unreachable rather than vanishing, since a check that disappears reads like a pass.
            SortedDictionary<string, string> afterBoot = null, afterReload = null;
            string unavailable = null;
            try
            {
                Features.Comms.CommsStartup.ApplyAtBoot();
                afterBoot = Features.Comms.CommsPresentation.Fields();

                ReloadEverything();
                afterReload = Features.Comms.CommsPresentation.Fields();
            }
            catch (System.Exception ex) when (ex is FileNotFoundException || ex is System.TypeInitializationException
                                              || ex is System.TypeLoadException)
            {
                unavailable = "needs a running server (RWT assemblies absent)";
            }

            if (unavailable != null)
            {
                r.Add(Diagnostics.KmhSelfTestResult.Skipped("startup: a clean boot and `kmh reload all` reach the same Communications state", unavailable));
                r.Add(Diagnostics.KmhSelfTestResult.Skipped("startup: reloading again changes nothing, so the state is genuinely settled", unavailable));
                r.Add(Diagnostics.KmhSelfTestResult.Skipped("startup: the comparison covers chat presentation, staff, media and capabilities", unavailable));
                r.Add(Diagnostics.KmhSelfTestResult.Skipped("startup: applying is what re-reads the file, so a late rewrite cannot be missed", unavailable));
            }
            else
            {
                List<string> diffs = Features.Comms.CommsPresentation.Diff(afterBoot, afterReload);
                r.Add(("startup: a clean boot and `kmh reload all` reach the same Communications state",
                       diffs.Count == 0,
                       diffs.Count == 0 ? $"{afterBoot.Count} field(s) compared" : string.Join(" | ", diffs)));

                // A value that only settles on the second pass is still a boot-order bug.
                ReloadEverything();
                List<string> again = Features.Comms.CommsPresentation.Diff(afterReload, Features.Comms.CommsPresentation.Fields());
                r.Add(("startup: reloading again changes nothing, so the state is genuinely settled",
                       again.Count == 0, again.Count == 0 ? "" : string.Join(" | ", again)));

                r.Add(("startup: the comparison covers chat presentation, staff, media and capabilities",
                       afterBoot.ContainsKey("chat.theme.accent") && afterBoot.ContainsKey("chat.discord.marker")
                       && afterBoot.ContainsKey("staff.wire") && afterBoot.ContainsKey("staff.badges")
                       && afterBoot.ContainsKey("media.resolver") && afterBoot.ContainsKey("media.src.bytes")
                       && afterBoot.ContainsKey("chat.image.maxbytes") && afterBoot.ContainsKey("chat.image.hosts")
                       && afterBoot.ContainsKey("capabilities") && afterBoot.ContainsKey("feature.chat"),
                       afterBoot.Count + " field(s)"));

                // A config generated late but read from a cache filled earlier would not take effect until a restart.
                r.Add(("startup: applying is what re-reads the file, so a late rewrite cannot be missed",
                       ReadsFromDiskAfterApply(), ""));
            }

            // The role map rides the hello, so a historic message badges correctly even when its author is offline.
            var multi = new Features.Identity.StaffConfig
            {
                ShowStaffBadges = true,
                Owners     = new List<string> { "KNAPPE0" },
                Admins     = new List<string> { "KNAPPE0" },
                Moderators = new List<string> { "KNAPPE0" },
                Ops        = new List<string> { "KNAPPE0" },
                Developers = new List<string> { "Test" },
            };
            string wire = multi.RoleWire();
            r.Add(("staff: the role map names every listed member",
                   wire.Contains("KNAPPE0:owner") && wire.Contains("Test:developer"), wire));
            // Four roles at once: the badge must be the highest, never whichever list happened to be walked last.
            r.Add(("staff: a member of several roles resolves to the highest, deterministically",
                   wire.IndexOf("KNAPPE0:owner", System.StringComparison.Ordinal) >= 0
                   && !wire.Contains("KNAPPE0:admin") && !wire.Contains("KNAPPE0:moderator")
                   && !wire.Contains("KNAPPE0:op"), wire));
            r.Add(("staff: badges off means no role map leaves the server at all",
                   new Features.Identity.StaffConfig { ShowStaffBadges = false,
                       Owners = new List<string> { "KNAPPE0" } }.RoleWire() == "", ""));
            r.Add(("staff: an empty roster produces an empty map, not a malformed one",
                   new Features.Identity.StaffConfig { ShowStaffBadges = true }.RoleWire() == "", ""));

            int before = Features.Comms.CommsStartup.Revision;
            Features.Comms.CommsStartup.ApplyChat(push: false);
            r.Add(("startup: applying Communications advances the revision",
                   Features.Comms.CommsStartup.Revision > before,
                   $"{before} -> {Features.Comms.CommsStartup.Revision}"));

            string helloSrc2 = ReadSource(Path.Combine("SubProtocol", "KmhHandshakeHandler.cs"));
            if (helloSrc2 != null)
                r.Add(("startup: the hello carries the role map and the revision",
                       helloSrc2.Contains("staff_roles") && helloSrc2.Contains("comms_rev"), ""));

            // Two hello acks for one connection arrive on different threads; a lost race left it never marked compatible.
            {
                var conn = new ServerClient(null, null, createListener: false);
                int threw = 0;
                System.Threading.Tasks.Parallel.For(0, 20000, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
                {
                    try { SubProtocol.KmhHandshakeHandler.StoreClientCaps(conn, i % 2 == 0 ? new[] { "a" } : new[] { "b" }); }
                    catch (Exception) { System.Threading.Interlocked.Increment(ref threw); }
                });
                bool stored = SubProtocol.KmhHandshakeHandler.ClientDeclares(conn, "a")
                           || SubProtocol.KmhHandshakeHandler.ClientDeclares(conn, "b");
                r.Add(("startup: concurrent hello acks for one connection record its capabilities without throwing",
                       threw == 0 && stored, $"{threw} of 20000 threw"));
            }

            // Balanced is a real preset, not a label: the zeros in Economy.json are Custom-only fields.
            var balanced = new Features.Economy.EconomyConfig
            {
                EconomyMode = "Balanced",
                Custom = new Features.Economy.CustomEconomyRules
                {
                    DepositFeePercent = 0, WithdrawFeePercent = 0,
                    DepositCooldownSeconds = 0, WithdrawCooldownSeconds = 0,
                },
            };
            Features.Economy.EconomyPolicy bp = balanced.ResolvePolicy();
            r.Add(("economy: Balanced applies real friction even when the Custom fields are all zero",
                   bp.DepositFeePct == 1.0 && bp.WithdrawFeePct == 1.0
                   && bp.DepositCooldownSec == 5 && bp.WithdrawCooldownSec == 5,
                   $"{bp.DepositFeePct}%/{bp.WithdrawFeePct}%, {bp.DepositCooldownSec}s/{bp.WithdrawCooldownSec}s"));
            r.Add(("economy: only Custom reads the granular fields",
                   new Features.Economy.EconomyConfig
                   {
                       EconomyMode = "Custom",
                       Custom = new Features.Economy.CustomEconomyRules { DepositFeePercent = 7 },
                   }.ResolvePolicy().DepositFeePct == 7.0, ""));

            // These caps are live under every mode, unlike the Custom-only fields above.
            var freshEco = new Features.Economy.EconomyConfig();
            r.Add(("economy: the always-live transaction caps are sane for a new server",
                   freshEco.Treasury.MaxSilverDepositPerTx == 1_000_000 && freshEco.Treasury.MaxItemDepositQtyPerTx == 25_000,
                   $"{freshEco.Treasury.MaxSilverDepositPerTx} silver / {freshEco.Treasury.MaxItemDepositQtyPerTx} items"));
            r.Add(("mail: a new server caps an attachment well below a billion",
                   new Features.Mail.MailConfig().MaxAttachSilver == 500_000, ""));
            r.Add(("frontier: a new v1.3.0 server has Frontier Operations on",
                   new Features.Frontier.FrontierConfig().Enabled, ""));

            // Custom's premium is the archetype multiplier, not the site scalar; conflating them cuts every price by 55%.
            r.Add(("sites: Custom costs 1.35x a preset through the archetype multiplier",
                   System.Math.Abs(Features.Sites.SiteArchetypeRegistry.Get(Features.Sites.SiteArchetypes.Custom).CostMultiplier - 1.35) < 0.001,
                   Features.Sites.SiteArchetypeRegistry.Get(Features.Sites.SiteArchetypes.Custom).CostMultiplier.ToString()));
            r.Add(("sites: the global price scalar is left at 3.0 and is NOT the Custom premium",
                   System.Math.Abs(new Features.Sites.SitesConfig().Costs.PriceMultiplier - 3.0) < 0.001, ""));

            // A diff that cannot report a difference would make the whole suite decorative.
            var left  = new SortedDictionary<string, string>(System.StringComparer.Ordinal) { { "a", "1" }, { "b", "2" } };
            var right = new SortedDictionary<string, string>(System.StringComparer.Ordinal) { { "a", "9" }, { "c", "3" } };
            List<string> demo = Features.Comms.CommsPresentation.Diff(left, right);
            r.Add(("startup: the comparison can actually see a difference",
                   demo.Count == 3 && demo[0].Contains("a:"), string.Join(" | ", demo)));

            // A config wired only into EnsureGenerated would be on disk and absent from what clients are told.
            string startupSrc = ReadSource(Path.Combine("Features", "Comms", "CommsStartup.cs"));
            if (startupSrc != null)
            {
                // Called by the boot path, not merely declared beside it.
                List<string> boot = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Comms.CommsStartup", "ApplyAtBoot");
                r.Add(("startup: chat, staff and media are all applied by the shared boot path",
                       boot.Contains("ApplyChat") && boot.Contains("ApplyStaff") && boot.Contains("ApplyMedia"),
                       string.Join(",", boot.FindAll(n => n.StartsWith("Apply", StringComparison.Ordinal)))));
                // Each apply drops the cached config first, or boot keeps whatever was read before the migration rewrote it.
                r.Add(("startup: applying drops the cached config so the file is genuinely re-read",
                       startupSrc.Contains("Chat.ChatConfig.Reload()")
                       && startupSrc.Contains("Identity.StaffConfig.Reload()")
                       && startupSrc.Contains("Media.MediaConfig.Reload()"), ""));
                r.Add(("startup: boot does not push to clients, because none are connected yet",
                       startupSrc.Contains("ApplyChat(push: false)") && startupSrc.Contains("ApplyStaff(push: false)")
                       && startupSrc.Contains("ApplyMedia(push: false)"), ""));
            }

            // Each hello makes a client re-request every snapshot, and `kmh reload all` touches five areas.
            if (startupSrc != null)
                r.Add(("startup: hello pushes can be batched, so one reload is one handshake",
                       startupSrc.Contains("BeginBatch") && startupSrc.Contains("EndBatch")
                       && startupSrc.Contains("_batchDepth > 0) { _batchWanted = true; return; }"), ""));

            // Comments stripped: one names BeginBatch on the line above the real call.
            string cmdSrc = KmhSourceProbe.Code(ReadSource(Path.Combine("AdminCommands", "KmhServerCommands.cs")));
            if (cmdSrc != null)
            {
                int begin = cmdSrc.IndexOf("CommsStartup.BeginBatch();", System.StringComparison.Ordinal);
                int end   = cmdSrc.IndexOf("finally { Features.Comms.CommsStartup.EndBatch(); }", System.StringComparison.Ordinal);
                r.Add(("startup: `reload all` opens and closes a batch around every area it reloads",
                       begin > 0 && end > begin, $"begin@{begin} end-in-finally@{end}"));
            }

            // Reload must route through the same apply rather than keeping its own copy of the logic.
            string reloadSrc = ReadSource(Path.Combine("AdminCommands", "KmhConfigReload.cs"));
            if (reloadSrc != null)
            {
                r.Add(("startup: `kmh reload` calls the same apply boot does, not a parallel implementation",
                       reloadSrc.Contains("CommsStartup.ApplyChat(push: true)")
                       && reloadSrc.Contains("CommsStartup.ApplyStaff(push: true)")
                       && reloadSrc.Contains("CommsStartup.ApplyMedia(push: true)"), ""));
            }

            // Ordering is the whole bug, so it is asserted against the source rather than left to a comment.
            string mainSrc = ReadSource("Main.cs");
            if (mainSrc != null)
            {
                int backfill = mainSrc.IndexOf("KmhConfigMigration.Prepare", System.StringComparison.Ordinal);
                int gate     = mainSrc.IndexOf("KmhConfigValidation.GateOnBoot", System.StringComparison.Ordinal);
                int apply    = mainSrc.IndexOf("CommsStartup.ApplyAtBoot", System.StringComparison.Ordinal);
                r.Add(("startup: Communications is applied after config migration and the boot gate, never before",
                       apply > 0 && backfill > 0 && gate > 0 && apply > backfill && apply > gate,
                       $"migrate@{backfill} gate@{gate} apply@{apply}"));

                int ensureChat = mainSrc.IndexOf("ChatConfig.EnsureGenerated", System.StringComparison.Ordinal);
                int ensureMedia = mainSrc.IndexOf("MediaConfig.EnsureGenerated", System.StringComparison.Ordinal);
                int ensureStaff = mainSrc.IndexOf("StaffConfig.EnsureGenerated", System.StringComparison.Ordinal);
                r.Add(("startup: every Communications config is generated before it is applied",
                       ensureChat > 0 && ensureMedia > 0 && ensureStaff > 0
                       && apply > ensureChat && apply > ensureMedia && apply > ensureStaff,
                       $"chat@{ensureChat} media@{ensureMedia} staff@{ensureStaff} apply@{apply}"));
            }

            // The handshake must not advertise Communications state before it exists.
            string helloSrc = ReadSource(Path.Combine("SubProtocol", "KmhHandshakeHandler.cs"));
            if (helloSrc != null)
                r.Add(("startup: a handshake arriving early applies the configuration instead of sending defaults",
                       helloSrc.Contains("CommsStartup.Ready") && helloSrc.Contains("CommsStartup.ApplyAtBoot"), ""));

            r.Add(("startup: readiness is recorded, so a log can say whether a handshake beat it",
                   unavailable != null || (Features.Comms.CommsStartup.Ready
                                           && Features.Comms.CommsStartup.ReadyUtc != System.DateTime.MinValue),
                   unavailable ?? ""));

            FourthSpeed(r);
            return r;
        }

        // The switch reaches players only through the hello, so the real hello is captured rather than the config read.
        private static void FourthSpeed(List<(string, bool, string)> r)
        {
            string path = Path.Combine(Path.GetTempPath(), "kmh-features-" + System.Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(path, "{ \"SchemaVersion\": 1, \"Chat\": true, \"Reports\": true }");
                bool loaded = JsonFileStore.TryLoad(path, out Features.FeaturesConfig old) && old != null;
                r.Add(("fourth speed: a new server and a Features.json written before the switch existed both have it on",
                       new Features.FeaturesConfig().FourthSpeed && loaded && old.FourthSpeed,
                       $"new {new Features.FeaturesConfig().FourthSpeed}, older file loaded {loaded} -> {old?.FourthSpeed}"));
            }
            finally { try { File.Delete(path); } catch (IOException) { } }

            Features.FeaturesConfig cfg = Features.FeaturesConfig.Current;
            bool had = cfg.FourthSpeed;
            var hadOut = SubProtocol.KmhRouter.OutboundForTest;
            try
            {
                var sent = new List<(ServerClient client, string kind, object data)>();
                SubProtocol.KmhRouter.OutboundForTest = (c, k, d) => sent.Add((c, k, d));
                (string Disabled, string Caps) Hello(bool on)
                {
                    cfg.FourthSpeed = on;
                    sent.Clear();
                    ServerClient c = KmhSecurityMinorSelfTest.Client("selftest_4x_" + System.Guid.NewGuid().ToString("N").Substring(0, 8));
                    Features.Enforcement.EnforcementAdmission.AdmitUnheldForTest(c);
                    SubProtocol.KmhHandshakeHandler.SendHelloTo(c);
                    var hello = sent.Find(s => s.kind == SubProtocol.KmhProtocol.Kind.Hello);
                    if (hello.data == null) return (null, null);
                    Newtonsoft.Json.Linq.JObject o = Newtonsoft.Json.Linq.JObject.FromObject(hello.data);
                    return ((string)o["disabled"], (string)o["capabilities"]);
                }
                bool Lists(string csv, string token) => csv != null && System.Array.IndexOf(csv.Split(','), token) >= 0;

                (string onDisabled, string onCaps) = Hello(true);
                r.Add(("fourth speed: with the switch on the hello advertises fourth_speed and does not list it as disabled",
                       Lists(onCaps, "fourth_speed") && onDisabled != null && !Lists(onDisabled, "fourth_speed") && cfg.IsEnabled("fourth_speed"),
                       $"disabled='{onDisabled}', capabilities='{onCaps}'"));

                (string offDisabled, string offCaps) = Hello(false);
                r.Add(("fourth speed: FourthSpeed=false lists fourth_speed as disabled and still advertises it, so a client can say why",
                       Lists(offDisabled, "fourth_speed") && Lists(offCaps, "fourth_speed") && !cfg.IsEnabled("fourth_speed"),
                       $"disabled='{offDisabled}', capabilities='{offCaps}', IsEnabled={cfg.IsEnabled("fourth_speed")}"));
            }
            finally { cfg.FourthSpeed = had; SubProtocol.KmhRouter.OutboundForTest = hadOut; }
        }

        // Everything `kmh reload all` would do for Communications, through the same entry points.
        private static void ReloadEverything()
        {
            Features.Comms.CommsStartup.ApplyChat(push: false);
            Features.Comms.CommsStartup.ApplyStaff(push: false);
            Features.Comms.CommsStartup.ApplyMedia(push: false);
        }

        // A marker written to the file proves applying re-reads it rather than handing back a cached object.
        private static bool ReadsFromDiskAfterApply()
        {
            string path = KmhDataPaths.ChatConfigFile;
            // The runner never generates configs, so the file is written for the check and removed after.
            string original = File.Exists(path) ? File.ReadAllText(path) : null;
            try
            {
                Features.Chat.ChatConfig probe = Features.Chat.ChatConfig.LoadOrDefault();
                int was = probe.Limits.MaxRecentPerChannel;
                int want = was == 77 ? 78 : 77;
                probe.Limits.MaxRecentPerChannel = want;
                JsonFileStore.Save(path, probe);

                Features.Comms.CommsStartup.ApplyChat(push: false);
                return Features.Chat.ChatConfig.Current.Limits.MaxRecentPerChannel == want;
            }
            catch { return false; }
            finally
            {
                try { if (original != null) File.WriteAllText(path, original); else File.Delete(path); } catch { }
                Features.Comms.CommsStartup.ApplyChat(push: false);
            }
        }

        private static string ReadSource(string relative)
        {
            try
            {
                string dir = System.AppContext.BaseDirectory;
                for (int up = 0; up < 8 && dir != null; up++)
                {
                    string candidate = Path.Combine(dir, "Source", relative);
                    if (File.Exists(candidate)) return File.ReadAllText(candidate);
                    candidate = Path.Combine(dir, relative);
                    if (File.Exists(candidate)) return File.ReadAllText(candidate);
                    dir = Path.GetDirectoryName(dir);
                }
            }
            catch { }
            return null;
        }
    }
}
