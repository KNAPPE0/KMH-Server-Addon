using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.SubProtocol;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Features.Enforcement
{
    internal static class EnforcementAdmission
    {
        internal const string Capability = "preworld_enforcement_gate";
        internal const string VerifyKind = "kmh.enforcement.verified";
        internal const string FailKind = "kmh.enforcement.failed";
        private static readonly ConditionalWeakTable<ServerClient, EnforcementAdmissionSession> Sessions = new();
        private static long _generation;
        private static MethodInfo _postLogin;
        [ThreadStatic] private static ServerClient _releasing;
        internal static bool Ready { get; private set; }

        internal static bool IsControl(string kind) => kind == VerifyKind || kind == FailKind
            || kind == KmhProtocol.Kind.Hello || kind == KmhProtocol.Kind.HelloAck
            // Admitted while held: it is the message that ends a hold the client cannot satisfy.
            || kind == KmhProtocol.Kind.Incompatible
            || kind == KmhProtocol.Kind.Ping || kind == KmhProtocol.Kind.Pong
            || kind == KmhProtocol.Kind.EnforcementSnapshot || kind == KmhProtocol.Kind.EnforcementSnapshotRequest
            || kind == KmhProtocol.Kind.EnforcementProfileRequest || kind == KmhProtocol.Kind.EnforcementProfileBegin
            || kind == KmhProtocol.Kind.EnforcementProfileChunk || kind == KmhProtocol.Kind.EnforcementProfileEnd
            || kind == KmhProtocol.Kind.JoinTicket || kind == KmhProtocol.Kind.JoinVerified;

        // A declared simulated account, admitted without a hold when nothing else holds it.
        private static readonly ConditionalWeakTable<ServerClient, object> AdmittedUnheld = new();

        // Admitted without sign-in because it is declared simulated: it may stay connected, and nothing more.
        private static readonly ConditionalWeakTable<ServerClient, object> ExemptSims = new();

        internal static bool IsRestricted(ServerClient client)
            => client != null && ExemptSims.TryGetValue(client, out _) && Features.Global.KmhVerifiedPlayers.IdFor(client).Length == 0;

        // Refused at login but not yet disconnected: whatever it sent in the same write must not run as that account.
        private static readonly ConditionalWeakTable<ServerClient, object> RefusedAtLogin = new();

        internal static bool WasRefused(ServerClient client) => client != null && RefusedAtLogin.TryGetValue(client, out _);

        internal static bool IsHeld(ServerClient client)
        {
            if (client == null) return false;
            if (RefusedAtLogin.TryGetValue(client, out _)) return true;
            if (Sessions.TryGetValue(client, out var s)) return s.State != EnforcementAdmissionSession.Phase.Released;
            if (AdmittedUnheld.TryGetValue(client, out _)) return false;
            // Every login is held for sign-in, so a connection without a session has not been admitted yet.
            return true;
        }

        internal static bool HoldPostLoginForTest(ServerClient client) => HoldPostLogin(client);
        internal static void AdmitUnheldForTest(ServerClient client) => AdmittedUnheld.AddOrUpdate(client, true);

        // RWT's own refusals (ban, whitelist, version, mods) never reach PostLogin, and what came with the login must not run.
        internal static bool InstallDenyHold(Harmony harmony)
        {
            MethodInfo deny = AccessTools.DeclaredMethod(typeof(PM_Login), "DenyConnectionWithReason");
            if (deny == null || !deny.IsStatic || deny.GetParameters().Length < 2 || deny.GetParameters()[0].ParameterType != typeof(ServerClient))
                return false;
            harmony.Patch(deny, prefix: new HarmonyMethod(typeof(EnforcementAdmission), nameof(HoldDenied)));
            return true;
        }

        // A sign-in safeguard that could not be hooked stops the start: no server runs without it.
        internal static void Require(bool installed, string what)
        {
            if (!installed) throw new InvalidOperationException("Colony Nexus admission: " + what);
        }

        private static void HoldDenied(ServerClient __0) { if (__0 != null) RefusedAtLogin.AddOrUpdate(__0, true); }

        // RWT closes the account's other games at every login, before PostLogin: one with the password alone, never signed
        // in, would close a signed-in player's game. The close waits for the admission, as native PostLogin does.
        private static MethodInfo _closeOthers;
        private static readonly ConditionalWeakTable<ServerClient, object> OthersKept = new();
        [ThreadStatic] private static ServerClient _closing;

        internal static MethodInfo CloseOthersTarget() => AccessTools.DeclaredMethod(typeof(PM_Login), "RemoveOldClientSessions", new[] { typeof(ServerClient) });

        internal static bool InstallOldSessionHold(Harmony harmony)
        {
            MethodInfo close = CloseOthersTarget();
            if (close == null || !close.IsStatic || close.ReturnType != typeof(void)) return false;
            _closeOthers = close;
            harmony.Patch(close, prefix: new HarmonyMethod(typeof(EnforcementAdmission), nameof(HoldOldSessions)));
            return true;
        }

        private static bool HoldOldSessions(ServerClient __0)
        {
            if (__0 == null || ReferenceEquals(_closing, __0)) return true;
            OthersKept.AddOrUpdate(__0, true);
            return false;
        }

        private static void CloseOldSessions(ServerClient client)
        {
            if (_closeOthers == null || client == null || !OthersKept.TryGetValue(client, out _)) return;
            OthersKept.Remove(client);
            var previous = _closing;
            try { _closing = client; _closeOthers.Invoke(null, new object[] { client }); }
            catch (TargetInvocationException ex) { ServerLog.Warn($"Colony Nexus admission: closing the account's other games failed ({ex.InnerException?.GetType().Name})."); }
            finally { _closing = previous; }
        }

        internal static bool OthersKeptForTest(ServerClient client) => client != null && OthersKept.TryGetValue(client, out _);

        internal static bool ReleaseNativeForTest(ServerClient client)
        {
            var previous = _releasing;
            try { _releasing = client; return HoldPostLogin(client); }
            finally { _releasing = previous; }
        }

        internal static void HoldDeniedForTest(ServerClient client) => HoldDenied(client);

        internal static void Install(Harmony harmony)
        {
            _postLogin = AccessTools.DeclaredMethod(typeof(PM_Login), "PostLogin", new[] { typeof(ServerClient) });
            if (_postLogin == null || !_postLogin.IsStatic || _postLogin.ReturnType != typeof(void))
                throw new InvalidOperationException("Colony Nexus admission: unsupported RWT PostLogin signature.");
            harmony.Patch(_postLogin, prefix: new HarmonyMethod(typeof(EnforcementAdmission), nameof(HoldPostLogin)));
            Require(InstallDenyHold(harmony), "RWT's refusal call was not found, so what a refused login sent would run.");
            Require(InstallOldSessionHold(harmony), "RWT's close of an account's other games was not found, so a login that never signs in could close a signed-in player's game.");
            var checks = typeof(PM_Mods).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .Where(m => m.Name == "CheckForModConfigs" || m.Name == "CheckForModOrder").ToArray();
            if (checks.Length == 0)
            {
                // Older released schemas cannot carry settings or an order hash. Probe that exact shape,
                // rather than rejecting an owner's rebuild merely because its binary hash differs.
                if (!LegacyPresenceOnlyLayout(typeof(PM_Mods), typeof(PKT_Login)))
                    throw new InvalidOperationException("Colony Nexus admission: unknown RWT layout without settings/order targets.");
            }
            else
            {
                if (checks.Length != 2 || checks.Select(m => m.Name).Distinct().Count() != 2
                    || checks.Any(m => !IsConfigCheckSignature(m)))
                    throw new InvalidOperationException("Colony Nexus admission: unsupported RWT settings/order signature.");
                foreach (var check in checks)
                    harmony.Patch(check, prefix: new HarmonyMethod(typeof(EnforcementAdmission), nameof(SuppressConfigCheck)));
            }
            var enqueue = AccessTools.DeclaredMethod(typeof(Listener), "EnqueuePacket", new[] { typeof(PacketHeader), typeof(object) });
            if (enqueue == null || enqueue.ReturnType != typeof(void))
                throw new InvalidOperationException("Colony Nexus admission: unsupported RWT packet enqueue signature.");
            if (!RwtCompat.TargetClientResolved)
                throw new InvalidOperationException("Colony Nexus admission: RWT Listener has no TargetClient.");
            harmony.Patch(enqueue, prefix: new HarmonyMethod(typeof(EnforcementAdmission), nameof(FilterPacket)));
            Require(InstallInboundGate(harmony), "RWT's packet dispatch was not found, so a player who has not signed in could act in the world.");
            KmhRouter.RegisterHandler(VerifyKind, OnVerified);
            KmhRouter.RegisterHandler(FailKind, (c, e) => { if (Matches(c, e)) Fail(c, "client declined or could not apply: " + ClientReason(e?.GetString("reason"))); });
            Ready = true;
            ServerLog.Diag("Colony Nexus admission RWT assembly: " + typeof(PM_Login).Assembly.FullName
                + "; SHA256=" + RwtAssemblyHash() + "; target=" + _postLogin);
            ServerLog.Diag("Colony Nexus admission ready: PostLogin held; RWT presence unchanged; settings/order suppression follows Enforcement.Enabled.");
        }

        // RWT's on-disk assembly, never KMH's own, which is embedded in the single-file publish and has no Location.
        private static string RwtAssemblyHash()
        {
            try
            {
#pragma warning disable IL3000 // RWT is a separate on-disk assembly; the single-file rule is about ours.
                string path = typeof(PM_Login).Assembly.Location;
#pragma warning restore IL3000
                if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return "(not on disk)";
                using var digest = System.Security.Cryptography.SHA256.Create();
                return Convert.ToHexString(digest.ComputeHash(System.IO.File.ReadAllBytes(path)));
            }
            catch (Exception ex) { return "(unavailable: " + ex.GetType().Name + ")"; }
        }

        internal static bool LegacyPresenceOnlyLayout(Type mods, Type login)
        {
            var presence = AccessTools.DeclaredMethod(mods, "CheckIfModConflict", new[] { typeof(ServerClient), login });
            var config = (login.GetProperty("RunningMods") ?? login.GetProperty("_runningMods"))?.PropertyType;
            var list = config?.GetProperty("ModConfigs")?.PropertyType;
            if (presence == null || presence.ReturnType != typeof(bool) || !presence.IsStatic
                || config == null || list == null || !list.IsGenericType
                || list.GetGenericTypeDefinition() != typeof(System.Collections.Generic.List<>)) return false;
            var row = list.GetGenericArguments()[0];
            return row.Name == "ModConfig" && row.GetProperty("Settings") == null
                && config.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .All(p => p.Name == "ModConfigs" || p.Name == "BypassMods");
        }

        internal static bool IsConfigCheckSignature(MethodInfo method)
            => method != null && method.IsStatic && method.ReturnType == typeof(bool)
                && method.GetParameters().Length == 2
                && method.GetParameters()[0].ParameterType == typeof(ServerClient)
                && method.GetParameters()[1].ParameterType.FullName == "RTShared.Files.Configs.FL_ModConfig";

        private static bool SuppressConfigCheck(ref bool __result)
            => RunNativeConfigCheck(EnforcementConfig.Current.Enabled, ref __result);

        internal static bool RunNativeConfigCheck(bool enabled, ref bool result)
        {
            if (!enabled) return true;
            result = false;
            return false;
        }

        private static bool HoldPostLogin(ServerClient __0)
        {
            if (ReferenceEquals(_releasing, __0)) { CloseOldSessions(__0); return true; }
            // A start that failed part-way leaves sign-in, stores and transfer safeguards incomplete: nobody is admitted.
            if (Maintenance.KmhReadiness.State == Maintenance.KmhReadyState.Failed)
            { RefusedAtLogin.AddOrUpdate(__0, true); Fail(__0, "Colony Nexus did not start - " + Maintenance.KmhReadiness.Reason); return false; }
            // Before RWT's own login sends the world, whether or not enforcement holds the session.
            if (Features.Moderation.BanGate.RefuseIfBanned(__0) || Features.Identity.AccountNameGuard.RefuseIfShared(__0))
            { RefusedAtLogin.AddOrUpdate(__0, true); return false; }
            if (Sessions.TryGetValue(__0, out _)) return false;
            bool enforce = EnforcementConfig.Current.Enabled;
            // The owner's own listed sessions: counted as simulated, never as players, so there is no one to sign in.
            bool sim = Features.Simulation.SimulatedAccounts.IsSimulated(__0?.GetData<UserFile>()?.Username);
            if (sim && !Features.Simulation.SimulatedColonyGate.Installed)
            { RefusedAtLogin.AddOrUpdate(__0, true); Fail(__0, "simulated accounts are refused: RWT could not be made to treat them as offline, so what is sent to them would be lost"); return false; }
            if (sim) ExemptSims.AddOrUpdate(__0, true);
            if (sim && !enforce) { AdmittedUnheld.AddOrUpdate(__0, true); CloseOldSessions(__0); return true; }
            if (!Ready) { Fail(__0, "RWT interop is not ready"); return false; }
            var s = Sessions.GetValue(__0, c => new EnforcementAdmissionSession(KmhServerIdentity.Id,
                EnforcementProfile.Hash, Interlocked.Increment(ref _generation), PolicyFor(c), enforce, identityProven: sim));
            KmhHandshakeHandler.SendHelloTo(__0);
            _ = Expire(__0, s);
            return false;
        }

        // Two clocks: reaching the ack is a round trip, while everything after it can include a consent prompt a
        // person has to read. One timer for both let a client that never acks hold PostLogin for five minutes.
        internal static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(30);
        internal static readonly TimeSpan AdmissionTimeout = TimeSpan.FromMinutes(5);
        // Sign-in alone is one round trip to Global, and a client that fails it says so at once.
        internal static readonly TimeSpan IdentityTimeout = TimeSpan.FromSeconds(90);

        private static async System.Threading.Tasks.Task Expire(ServerClient client, EnforcementAdmissionSession session)
        {
            await System.Threading.Tasks.Task.Delay(HelloTimeout);
            lock (session.Sync)
            {
                if (session.State == EnforcementAdmissionSession.Phase.Released) return;
                if (session.State == EnforcementAdmissionSession.Phase.AwaitingHello)
                {
                    Fail(client, $"no Colony Nexus handshake within {(int)HelloTimeout.TotalSeconds}s - the client is not "
                               + $"running a Colony Nexus build that speaks protocol v{KmhProtocol.CurrentVersion}");
                    return;
                }
            }

            TimeSpan limit = session.EnforcementRequired ? AdmissionTimeout : IdentityTimeout;
            await System.Threading.Tasks.Task.Delay(limit - HelloTimeout);
            lock (session.Sync)
                if (session.Pending)
                    Fail(client, session.IdentityPending
                        ? $"admission timed out: no Colony Nexus sign-in was confirmed within {(int)limit.TotalSeconds}s"
                        : $"admission timed out: the client did not confirm its settings within {(int)limit.TotalMinutes} minutes");
        }

        internal static bool HandleHello(ServerClient client)
        {
            if (!Sessions.TryGetValue(client, out var s)) return false;
            if (s.State == EnforcementAdmissionSession.Phase.Released) return false;
            if (!s.EnforcementRequired)
            {
                if (s.AcceptHello(true) && s.TryReleaseIfReady()) Release(client, s, "IdentityVerified");
                return true;
            }
            if (!s.AcceptHello(KmhHandshakeHandler.ClientDeclares(client, Capability)))
                Fail(client, "client is missing " + Capability);
            else EnforcementHandler.SendSnapshotTo(client);
            return true;
        }

        internal static bool AwaitingIdentity(ServerClient client)
            => client != null && Sessions.TryGetValue(client, out var s) && s.IdentityPending;

        internal static void IdentityProven(ServerClient client)
        {
            if (client == null || !Sessions.TryGetValue(client, out var s)) return;
            if (s.ProveIdentity()) Release(client, s, "IdentityVerified");
        }

        // The player is told why before the disconnect; a session already admitted is never refused here.
        internal static void RefuseIdentity(ServerClient client, string reason)
        {
            if (!AwaitingIdentity(client)) return;
            KmhRouter.SendTo(client, KmhProtocol.Kind.JoinVerified, new { ok = false, reason, refused = true });
            Fail(client, "sign-in not confirmed: " + reason);
        }

        // Native PostLogin runs once, under the session lock, whichever condition completed the admission.
        private static void Release(ServerClient client, EnforcementAdmissionSession s, string resolution)
        {
            lock (s.Sync)
            {
                ServerLog.Info($"Colony Nexus admission VERIFIED -> Released ({s.Id}, {resolution}); releasing native PostLogin once.");
                var previous = _releasing;
                try { _releasing = client; _postLogin.Invoke(null, new object[] { client }); }
                catch (TargetInvocationException ex) { Fail(client, "native PostLogin failed: " + ex.InnerException?.Message); }
                finally { _releasing = previous; }
            }
        }

        internal static object Bind(ServerClient client, object data)
        {
            var payload = data == null ? new JObject() : JObject.FromObject(data);
            if (Sessions.TryGetValue(client, out var s))
            {
                payload["admission_id"] = s.Id;
                payload["server_id"] = s.ServerId;
                payload["admission_generation"] = s.Generation;
                payload["admission_hash"] = s.ProfileHash;
            }
            return payload;
        }

        internal static bool Matches(ServerClient client, KmhEnvelope env)
            => client != null && env != null && Sessions.TryGetValue(client, out var s)
                && env.GetString("admission_id") == s.Id && env.GetString("server_id") == s.ServerId
                && env.GetLong("admission_generation") == s.Generation && env.GetString("admission_hash") == s.ProfileHash;

        private static void OnVerified(ServerClient client, KmhEnvelope env)
        {
            if (!Matches(client, env) || !KmhRouter.IsLive(client)) return;
            var s = Sessions.GetValue(client, _ => throw new InvalidOperationException());
            lock (s.Sync)
            {
                if (s.State == EnforcementAdmissionSession.Phase.Released) return;
                if (s.ProfileHash != (EnforcementProfile.Hash ?? "") || s.ServerId != KmhServerIdentity.Id || s.Policy != PolicyFor(client))
                { Fail(client, "profile changed during admission; reconnect"); return; }
                string resolution = EnforcementConfig.Current.AdminBypass && client.GetData<UserFile>()?.IsAdmin == true
                    ? "AdminBypass" : !EnforcementProfile.HasProfile ? "NoProfile" : "ProfileVerified";
                if (env.GetString("resolution") != resolution) { Fail(client, "admission resolution does not match server policy"); return; }
                if (!s.TryRelease(env.GetString("admission_id"), env.GetString("server_id"),
                    env.GetString("admission_hash"), env.GetLong("admission_generation"), env.GetBool("active"))) return;
                Release(client, s, resolution);
            }
        }

        internal static void Fail(ServerClient client, string reason)
        {
            if (client == null) return;
            if (Sessions.TryGetValue(client, out var s)) s.Fail();
            ServerLog.Warn($"Colony Nexus admission refused for {client.GetData<UserFile>()?.Username ?? "a connection not logged in yet"}: {reason}");
            client.Listener?.MarkForDisconnect();
        }

        // The client's own words are untrusted and may reach the Discord console feed: letters, digits and plain punctuation only.
        internal static string ClientReason(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "no reason given";
            var sb = new System.Text.StringBuilder(Math.Min(raw.Length, 160));
            foreach (char c in raw)
            {
                if (sb.Length >= 160) break;
                sb.Append(char.IsLetterOrDigit(c) || " .,:;'()-/".IndexOf(c) >= 0 ? c : ' ');
            }
            return sb.ToString().Trim();
        }

        private static string PolicyFor(ServerClient client)
        {
            var cfg = EnforcementConfig.Current;
            return string.Join("|", cfg.Enabled, cfg.AdminBypass, cfg.PreservePersonalFields,
                client?.GetData<UserFile>()?.IsAdmin == true,
                string.Join("\n", (cfg.SafeMods ?? Array.Empty<string>()).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)));
        }

        // Includes unsolicited native broadcasts, which can run independently of PostLogin.
        private static bool FilterPacket(Listener __instance, PacketHeader __0, object __1)
        {
            if (!IsHeld(RwtCompat.TargetClientOf(__instance))) return true;
            if (__0.Equals(RwtCompat.ChatHeader))
                return __1 is PKT_Chat chat && IsControl(KmhEnvelope.TryParse(chat.Message)?.Kind);
            return AllowedWhileHeld(__0.ToString());
        }

        // RWT runs whatever a logged-in connection sends as that account, before PostLogin or not.
        internal static MethodInfo InboundDispatch()
        {
            Type net = typeof(PM_Login).Assembly.GetType(typeof(PM_Login).Namespace.Split('.')[0] + ".Hooks.TCPNetwork.ServerNetwork");
            return (net == null ? null : AccessTools.Property(net, "OnReadPacket")?.GetValue(null) as Action<PacketHeader, byte[], ServerClient>)?.Method;
        }

        internal static bool InstallInboundGate(Harmony harmony)
        {
            MethodInfo dispatch = InboundDispatch();
            if (dispatch == null) return false;
            harmony.Patch(dispatch, prefix: new HarmonyMethod(typeof(EnforcementAdmission), nameof(FilterInbound)));
            return true;
        }

        private static bool FilterInbound(PacketHeader __0, byte[] __1, ServerClient __2)
        {
            if (MayRun(__0, __1, __2)) return true;
            if (KmhRouter.MayLog(__2, "held-inbound"))
                ServerLog.Warn($"Colony Nexus admission: dropped {__0} from {__2.GetData<UserFile>()?.Username ?? "a connection not logged in yet"}, which has not signed in.");
            return false;
        }

        internal static bool MayRun(PacketHeader header, byte[] bytes, ServerClient client)
        {
            if (!IsHeld(client)) return true;
            string h = header.ToString();
            return AllowedInboundWhileHeld(h) && (h != "Chat" || IsColonyNexusMessage(bytes));
        }

        // Until sign-in a connection may only finish logging in; Chat only for Colony Nexus's own messages, which carry the sign-in.
        internal static bool AllowedInboundWhileHeld(string header)
            => header == "Handshake" || header == "KeepAlive" || header == "Disconnect" || header == "Version" || header == "Login"
                || header == "ServerPassword" || header == "Chat" || header.StartsWith("ServerBrowser", StringComparison.Ordinal);

        // Every chat prefix (server, guild and link commands, the Discord bridge) reads plain lines and commands, never this form.
        internal static bool IsColonyNexusMessage(byte[] bytes)
        {
            try
            {
                PKT_Chat pkt = Serializer.ConvertBytesToObject<PKT_Chat>(bytes);
                return pkt != null && !pkt.IsCommand && pkt.Username == KmhProtocol.ClientUsername;
            }
            catch (Exception) { return false; }
        }

        // The browser report only ever goes to RWT's own browser connection, which has no admission session.
        internal static bool AllowedWhileHeld(string header)
            => header == "Handshake" || header == "KeepAlive" || header == "Version" || header == "Login"
                || header == "ServerPassword" || header == "HandshakeManager" || header == "KeepAliveManager"
                || header == "VersionManager" || header == "LoginManager" || header == "ServerPasswordManager"
                || header == "ServerBrowserTelemetry";
    }
}
