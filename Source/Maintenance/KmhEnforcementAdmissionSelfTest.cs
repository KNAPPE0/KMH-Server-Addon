using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using KMHServerAddon.Features.Enforcement;

namespace KMHServerAddon.Maintenance
{
    internal static class KmhEnforcementAdmissionSelfTest
    {
        public static List<(string, bool, string)> Run()
        {
            var result = new List<(string, bool, string)>();
            void Check(string name, bool ok) => result.Add((name, ok, ok ? "verified" : "failed"));
            // Signed in already, so these checks are about the settings condition alone.
            EnforcementAdmissionSession Fresh() => new("server", "profile", 11, identityProven: true);
            bool Release(EnforcementAdmissionSession s) => s.TryRelease(s.Id, "server", "profile", 11, true);
            var session = Fresh();
            Check("EnforcementPostLoginHeldUntilVerified", !Release(session));
            session.AcceptHello(true);
            Check("StaleAdmissionAckCannotRelease", !session.TryRelease("stale", "server", "profile", 11, true));
            Check("OldConnectionAckCannotReleaseNewConnection", !session.TryRelease(session.Id, "server", "profile", 10, true));
            Check("WrongServerCannotRelease", !session.TryRelease(session.Id, "other", "profile", 11, true));
            Check("HashMismatchNeverReleasesPostLogin", !session.TryRelease(session.Id, "server", "other", 11, true));
            Check("ApplyFailureNeverReleasesPostLogin", !session.TryRelease(session.Id, "server", "profile", 11, false));
            int released = 0;
            Parallel.For(0, 64, _ => { if (Release(session)) System.Threading.Interlocked.Increment(ref released); });
            Check("VerifiedAdmissionReleasesPostLoginOnce", released == 1);
            Check("DuplicateVerificationDoesNotReleaseTwice", !Release(session));
            Check("DuplicateHelloCannotReopenReleasedSession", !session.AcceptHello(true) && !Release(session));
            session = Fresh();
            Check("MissingKmhCapabilityNeverReleasesEnforcedServer", !session.AcceptHello(false) && !Release(session));
            session = Fresh(); session.AcceptHello(true); session.Fail();
            Check("DeclineNeverReleasesPostLogin", !Release(session));
            var next = Fresh(); next.AcceptHello(true);
            Check("OldTicketCannotReleaseNewSession", !next.TryRelease(session.Id, "server", "profile", 11, true));
            var waiting = Fresh(); bool beforeHello = waiting.Pending; waiting.AcceptHello(true); bool afterHello = waiting.Pending;
            var done = Fresh(); done.AcceptHello(true); Release(done);
            Check("OnlyAWaitingAdmissionTimesOutNotARefusedOrReleasedOne", beforeHello && afterHello && !session.Pending && !done.Pending);
            var unsigned = new EnforcementAdmissionSession("server", "profile", 11);
            unsigned.AcceptHello(true);
            bool settingsAlone = Release(unsigned);
            bool pending = unsigned.IdentityPending;
            Check("VerifiedSettingsNeverReleaseWithoutSignIn", !settingsAlone && pending && unsigned.ProveIdentity() && !unsigned.IdentityPending
                && !unsigned.ProveIdentity() && !Release(unsigned));
            var signedFirst = new EnforcementAdmissionSession("server", "profile", 11);
            signedFirst.AcceptHello(true);
            Check("SignInNeverReleasesAnEnforcedSessionWithoutVerifiedSettings", !signedFirst.ProveIdentity() && Release(signedFirst)
                && signedFirst.State == EnforcementAdmissionSession.Phase.Released);
            var identityOnly = new EnforcementAdmissionSession("server", "profile", 11, enforcementRequired: false);
            bool beforeAck = identityOnly.ProveIdentity();
            identityOnly.AcceptHello(true);
            Check("SignInOnlySessionReleasesOnceAtTheHelloWhenSignedInFirst", !beforeAck && identityOnly.TryReleaseIfReady()
                && !identityOnly.TryReleaseIfReady() && !identityOnly.ProveIdentity());
            var noSettings = new EnforcementAdmissionSession("server", "profile", 11, enforcementRequired: false);
            noSettings.AcceptHello(true);
            Check("SignInOnlySessionIgnoresSettingsAcksAndWaitsForSignIn", !Release(noSettings) && !noSettings.TryReleaseIfReady()
                && noSettings.ProveIdentity());
            var refused = new EnforcementAdmissionSession("server", "profile", 11, enforcementRequired: false);
            refused.AcceptHello(true); refused.Fail();
            Check("RefusedSessionNeverReleasesOnALateSignIn", !refused.ProveIdentity() && !refused.IdentityPending
                && refused.State == EnforcementAdmissionSession.Phase.Failed);
            string hostile = EnforcementAdmission.ClientReason("<@everyone> `ping`\n" + new string('x', 400));
            Check("ClientRefusalReasonIsLoggedAsPlainCappedText",
                EnforcementAdmission.ClientReason("Config profile refused: unsafe path.") == "Config profile refused: unsafe path."
                && hostile.Length <= 160 && hostile.IndexOfAny(new[] { '<', '>', '@', '`', '\n' }) < 0
                && EnforcementAdmission.ClientReason(null) == "no reason given");
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            var post = typeof(PM_Login).GetMethod("PostLogin", flags, null, new[] { typeof(ServerClient) }, null);
            Check("RwtInteropExactPostLoginSignatureResolves", post != null && post.ReturnType == typeof(void));
            var presence = typeof(PM_Mods).GetMethods(flags).Where(m => m.Name == "CheckIfModConflict").ToArray();
            Check("RwtRequiredModPresenceStillExists", presence.Length == 1 && presence[0].ReturnType == typeof(bool));
            Check("RwtPresenceIsNotAnAdmissionPatchTarget", !typeof(EnforcementAdmission).GetMethods(flags).Any(m => m.Name.Contains("ModConflict")));
            Check("RwtInteropUnknownSignatureFailsClosed", !EnforcementAdmission.IsConfigCheckSignature(null)
                && !EnforcementAdmission.IsConfigCheckSignature(post)
                && !EnforcementAdmission.LegacyPresenceOnlyLayout(typeof(KmhEnforcementAdmissionSelfTest), typeof(KmhEnforcementAdmissionSelfTest)));
            Check("RwtBrowserReportPassesAdmissionHold", EnforcementAdmission.AllowedWhileHeld("ServerBrowserTelemetry")
                && !EnforcementAdmission.AllowedWhileHeld("World"));
            Check("AdmissionFilterNeverCallsTargetClientDirectly", RwtCompat.TargetClientResolved
                && KmhIlReader.CallsMadeBy(typeof(EnforcementAdmission).FullName, "FilterPacket", 3, "get_TargetClient").Count == 0);
            bool reads;
            try
            {
                var listener = (Listener)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Listener));
                var client = (ServerClient)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ServerClient));
                reads = RwtCompat.TargetClientOf(listener) == null;
                const BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var set = typeof(Listener).GetProperty("TargetClient", inst)?.GetSetMethod(true);
                if (set != null) set.Invoke(listener, new object[] { client });
                else (typeof(Listener).GetField("<TargetClient>k__BackingField", inst) ?? typeof(Listener).GetField("TargetClient", inst)).SetValue(listener, client);
                reads &= ReferenceEquals(RwtCompat.TargetClientOf(listener), client);
            }
            catch (Exception) { reads = false; }
            Check("RwtListenerTargetClientReadsWhateverItsAccess", reads);
            Check("RwtGetterReadsPrivatePropertyAndFieldOnly", RwtCompat.InstanceGetter<ProbeChild, string>("Hidden")?.Invoke(new ProbeChild("f")) == "p"
                && RwtCompat.InstanceGetter<ProbeChild, string>("_field")?.Invoke(new ProbeChild("f")) == "f"
                && RwtCompat.InstanceGetter<ProbeChild, string>("Missing") == null
                && RwtCompat.InstanceGetter<ProbeChild, int>("Hidden") == null);
            // A declared simulated account skips sign-in, and with it everything but staying connected.
            {
                string simName = "selftest_simx_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                var sim = new ServerClient(null, null, createListener: false);
                sim.GetData<UserFile>(new UserFile { Username = simName });
                var person = new ServerClient(null, null, createListener: false);
                bool restricted, simReleased, signedIn, personFree;
                using (Features.Simulation.SimulatedAccounts.UseForTest(new Features.Simulation.SimulatedAccountsFile { Accounts = new List<string> { simName } }))
                {
                    bool hadEnforce = Features.Enforcement.EnforcementConfig.Current.Enabled;
                    bool hadGate = Features.Simulation.SimulatedColonyGate.Installed;
                    Features.Enforcement.EnforcementConfig.Current.Enabled = false;
                    Features.Simulation.SimulatedColonyGate.InstalledForTest(true);
                    try { simReleased = EnforcementAdmission.HoldPostLoginForTest(sim); }
                    finally { Features.Enforcement.EnforcementConfig.Current.Enabled = hadEnforce; Features.Simulation.SimulatedColonyGate.InstalledForTest(hadGate); }
                    restricted = EnforcementAdmission.IsRestricted(sim) && !EnforcementAdmission.IsHeld(sim);
                    Features.Global.KmhVerifiedPlayers.Record(sim, "selftest-global-" + simName, simName);
                    signedIn = !EnforcementAdmission.IsRestricted(sim);
                    Features.Global.KmhVerifiedPlayers.Forget(sim);
                    personFree = !EnforcementAdmission.IsRestricted(person) && !EnforcementAdmission.IsRestricted(null);
                }
                bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.SubProtocol.KmhRouter", "HandleInbound", 3).Contains("IsRestricted");
                Check("SimulatedAccountWithoutSignInIsRestrictedToControlMessages", simReleased && restricted && signedIn && personFree && wired);
            }
            // A start that failed part-way admits nobody, not even a declared simulated account.
            {
                string simName = "selftest_simf_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                var sim = new ServerClient(null, null, createListener: false);
                sim.GetData<UserFile>(new UserFile { Username = simName });
                var person = new ServerClient(null, null, createListener: false);
                person.GetData<UserFile>(new UserFile { Username = simName + "_person" });
                KmhReadyState was = KmhReadiness.State;
                bool hadEnforce = Features.Enforcement.EnforcementConfig.Current.Enabled;
                bool simIn = true, personIn = true;
                using (Features.Simulation.SimulatedAccounts.UseForTest(new Features.Simulation.SimulatedAccountsFile { Accounts = new List<string> { simName } }))
                {
                    KmhReadiness.ResetForTest(KmhReadyState.Failed);
                    Features.Enforcement.EnforcementConfig.Current.Enabled = false;
                    try { simIn = EnforcementAdmission.HoldPostLoginForTest(sim); personIn = EnforcementAdmission.HoldPostLoginForTest(person); }
                    catch (Exception) { }
                    finally { Features.Enforcement.EnforcementConfig.Current.Enabled = hadEnforce; KmhReadiness.ResetForTest(was); }
                }
                Check("FailedStartAdmitsNobodyNotEvenASimulatedAccount", !simIn && !personIn
                    && EnforcementAdmission.WasRefused(sim) && EnforcementAdmission.WasRefused(person) && EnforcementAdmission.IsHeld(person));
            }
            // Without RWT's offline check a simulated account is refused, since what is sent to it would be lost.
            {
                string simName = "selftest_simg_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                var sim = new ServerClient(null, null, createListener: false);
                sim.GetData<UserFile>(new UserFile { Username = simName });
                var other = new ServerClient(null, null, createListener: false);
                other.GetData<UserFile>(new UserFile { Username = simName + "b" });
                bool hadGate = Features.Simulation.SimulatedColonyGate.Installed;
                bool hadEnforce = Features.Enforcement.EnforcementConfig.Current.Enabled;
                bool simIn = true, otherIn = false;
                using (Features.Simulation.SimulatedAccounts.UseForTest(new Features.Simulation.SimulatedAccountsFile { Accounts = new List<string> { simName, simName + "b" } }))
                {
                    Features.Enforcement.EnforcementConfig.Current.Enabled = false;
                    try
                    {
                        Features.Simulation.SimulatedColonyGate.InstalledForTest(true);
                        otherIn = EnforcementAdmission.HoldPostLoginForTest(other);
                        Features.Simulation.SimulatedColonyGate.InstalledForTest(false);
                        simIn = EnforcementAdmission.HoldPostLoginForTest(sim);
                    }
                    catch (Exception) { }
                    finally { Features.Enforcement.EnforcementConfig.Current.Enabled = hadEnforce; Features.Simulation.SimulatedColonyGate.InstalledForTest(hadGate); }
                }
                Check("SimulatedAccountRefusedWhenRwtCannotTreatItAsOffline", otherIn && !simIn && EnforcementAdmission.WasRefused(sim) && !EnforcementAdmission.WasRefused(other));
            }
            // RWT runs what a logged-in connection sends as that account, held for sign-in or not.
            {
                const string id = "kmh.selftest.heldinbound";
                var harmony = new HarmonyLib.Harmony(id);
                var held = new ServerClient(null, null, createListener: false);
                held.GetData<UserFile>(new UserFile { Username = "selftest_held_" + Guid.NewGuid().ToString("N").Substring(0, 6) });
                var admitted = new ServerClient(null, null, createListener: false);
                admitted.GetData<UserFile>(new UserFile { Username = "selftest_in_" + Guid.NewGuid().ToString("N").Substring(0, 6) });
                EnforcementAdmission.AdmitUnheldForTest(admitted);
                var turnedAway = new ServerClient(null, null, createListener: false);
                EnforcementAdmission.HoldDeniedForTest(turnedAway);
                MethodInfo dispatch = EnforcementAdmission.InboundDispatch();
                bool hooked = false;
                try
                {
                    hooked = EnforcementAdmission.InstallInboundGate(harmony)
                        && HarmonyLib.Harmony.GetPatchInfo(dispatch)?.Prefixes.Any(p => p.owner == id) == true;
                }
                catch (Exception) { }
                finally { harmony.UnpatchAll(id); }
                bool shape = dispatch != null && dispatch.GetParameters().Select(p => p.ParameterType)
                    .SequenceEqual(new[] { typeof(PacketHeader), typeof(byte[]), typeof(ServerClient) });
                bool required = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Enforcement.EnforcementAdmission", "Install").Contains("InstallInboundGate");
                string[] world = { "Settlement", "Save", "Transfer", "WorldObject", "Market", "Map", "Event", "Raid", "Aid", "Site", "Road", "River", "Mod" };
                string[] login = { "Handshake", "KeepAlive", "Version", "Login", "ServerPassword", "ServerBrowserTelemetry" };
                byte[] Chat(string user, string text, bool command = false)
                    => Serializer.ConvertObjectToBytes(new PKT_Chat { Username = user, Message = text, IsCommand = command });
                string cn = SubProtocol.KmhProtocol.ClientUsername;
                byte[] signIn = Chat(cn, "{\"kind\":\"kmh.hello.ack\"}");
                bool Runs(string h, ServerClient c, byte[] b = null) => Enum.TryParse(h, out PacketHeader p) && EnforcementAdmission.MayRun(p, b, c);
                bool heldOut = world.All(h => !Runs(h, held) && !Runs(h, turnedAway)), heldLogin = login.All(h => Runs(h, held));
                bool admittedAll = world.Concat(login).All(h => Runs(h, admitted));
                Check("AdmissionHeldSessionReachesOnlyLoginNotTheWorld", hooked && shape && required && heldOut && heldLogin && admittedAll);

                // Chat prefixes run commands as the attached account, and the Discord bridge is a postfix that runs whatever a prefix says.
                bool heldChatOnlySignIn = Runs("Chat", held, signIn)
                    && !Runs("Chat", held, Chat("selftest", "hello everyone"))
                    && !Runs("Chat", held, Chat("selftest", "/kmh server status", command: true))
                    && !Runs("Chat", held, Chat(cn, "/kmh server status", command: true))
                    && !Runs("Chat", held, new byte[] { 1, 2, 3 }) && !Runs("Chat", held)
                    && !Runs("Chat", turnedAway, Chat("selftest", "hello everyone"));
                bool admittedChats = Runs("Chat", admitted, Chat("selftest", "hello everyone"))
                    && Runs("Chat", admitted, Chat("selftest", "/kmh server status", command: true)) && Runs("Chat", admitted, signIn);
                Check("AdmissionHeldSessionRunsNoChatCommandOrLine", heldChatOnlySignIn && admittedChats);
            }
            // RWT closes the account's other games at a login, before PostLogin: only a login that is let through may close them.
            {
                const string id = "kmh.selftest.oldsessions";
                var harmony = new HarmonyLib.Harmony(id);
                MethodInfo close = EnforcementAdmission.CloseOthersTarget();
                string tag = Guid.NewGuid().ToString("N").Substring(0, 6), simName = "selftest_olds_" + tag;
                ServerClient Named(string name)
                {
                    var c = new ServerClient(null, null, createListener: false);
                    c.GetData<UserFile>(new UserFile { Username = name });
                    return c;
                }
                ServerClient held = Named("selftest_oldh_" + tag), sim = Named(simName), turnedAway = Named("selftest_oldr_" + tag), admitted = Named("selftest_olda_" + tag);
                bool hooked = false, heldKept = false, simClosed = false, refusedKept = false, admittedClosed = false;
                KmhReadyState was = KmhReadiness.State;
                bool hadEnforce = Features.Enforcement.EnforcementConfig.Current.Enabled, hadGate = Features.Simulation.SimulatedColonyGate.Installed;
                try
                {
                    hooked = EnforcementAdmission.InstallOldSessionHold(harmony) && HarmonyLib.Harmony.GetPatchInfo(close)?.Prefixes.Any(p => p.owner == id) == true;
                    // Stands in for RWT's close, which would disconnect real games: it counts the calls that would run it.
                    harmony.Patch(close, prefix: new HarmonyLib.HarmonyMethod(typeof(KmhEnforcementAdmissionSelfTest).GetMethod(nameof(CountClose), BindingFlags.NonPublic | BindingFlags.Static)) { priority = HarmonyLib.Priority.Last });
                    _closeRuns = 0;
                    foreach (ServerClient c in new[] { held, sim, turnedAway, admitted }) close.Invoke(null, new object[] { c });
                    heldKept = _closeRuns == 0 && EnforcementAdmission.OthersKeptForTest(held);
                    Features.Enforcement.EnforcementConfig.Current.Enabled = false;
                    Features.Simulation.SimulatedColonyGate.InstalledForTest(true);
                    using (Features.Simulation.SimulatedAccounts.UseForTest(new Features.Simulation.SimulatedAccountsFile { Accounts = new List<string> { simName } }))
                        simClosed = EnforcementAdmission.HoldPostLoginForTest(sim) && _closeRuns == 1;
                    KmhReadiness.ResetForTest(KmhReadyState.Failed);
                    refusedKept = !EnforcementAdmission.HoldPostLoginForTest(turnedAway) && _closeRuns == 1 && EnforcementAdmission.OthersKeptForTest(turnedAway);
                    KmhReadiness.ResetForTest(was);
                    admittedClosed = EnforcementAdmission.ReleaseNativeForTest(admitted) && _closeRuns == 2 && !EnforcementAdmission.OthersKeptForTest(admitted);
                }
                catch (Exception) { }
                finally
                {
                    harmony.UnpatchAll(id);
                    KmhReadiness.ResetForTest(was);
                    Features.Enforcement.EnforcementConfig.Current.Enabled = hadEnforce;
                    Features.Simulation.SimulatedColonyGate.InstalledForTest(hadGate);
                }
                bool required = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Enforcement.EnforcementAdmission", "Install").Contains("InstallOldSessionHold");
                Check("AccountsOtherGamesCloseOnlyWhenTheNewLoginIsLetThrough", hooked && required && heldKept && simClosed && refusedKept && admittedClosed);
            }
            foreach (bool enabled in new[] { false, true })
            {
                bool resultValue = true;
                bool originalRuns = EnforcementAdmission.RunNativeConfigCheck(enabled, ref resultValue);
                Check(enabled ? "RwtConfigCheckSuppressedOnlyWhenKmhEnforcementEnabled" : "RwtConfigCheckRunsNormallyWhenKmhEnforcementDisabled",
                    originalRuns == !enabled && (!enabled || !resultValue));
                Check(enabled ? "RwtOrderCheckSuppressedOnlyWhenKmhEnforcementEnabled" : "RwtOrderCheckRunsNormallyWhenKmhEnforcementDisabled",
                    originalRuns == !enabled);
            }
            return result;
        }

        private static int _closeRuns;

        private static bool CountClose(bool __runOriginal)
        {
            if (__runOriginal) System.Threading.Interlocked.Increment(ref _closeRuns);
            return false;
        }

        private class Probe { private string Hidden => "p"; }
        private sealed class ProbeChild : Probe
        {
            private readonly string _field;
            public ProbeChild(string field) { _field = field; }
            public override string ToString() => _field;
        }
    }
}
