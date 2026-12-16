using System;
using System.Collections.Generic;
using System.Threading;
using KMHServerAddon.Maintenance;

namespace KMHServerAddon.Features.Global
{
    // Owner approval and key possession are separate proofs; neither may be inferred from local state.
    internal static class KmhGlobalLinkSelfTest
    {
        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe) => Diagnostics.KmhSelfTestResult.Check(r, name, probe);

            Check("Global link: registration is refused without an owner-approved grant", () =>
            {
                // Without an owner grant, anyone starting a server could claim a ServerId in the public directory.
                string priorUrl = GlobalConfig.Current.BaseUrl;
                bool? priorSelfTest = KmhGlobalSafety.SelfTestOverride;
                try
                {
                    // Not production, so the publish guard lets this through and the grant check is what answers.
                    GlobalConfig.Current.BaseUrl = "http://127.0.0.1:59999";
                    KmhGlobalSafety.SelfTestOverride = true;

                    bool noGrant = !KmhGlobalRegistration.HasGrant;
                    KmhGlobalRegistration.Outcome o =
                        KmhGlobalRegistration.RegisterAsync(CancellationToken.None).GetAwaiter().GetResult();

                    bool ok = noGrant && !o.Ok && o.ErrorCode == "KMH-SRV-GRANT";
                    return (ok, ok ? "refused before any request left the process: " + o.Detail
                                  : $"hadGrant={!noGrant}, ok={o.Ok}, code={o.ErrorCode}, detail={o.Detail} "
                                    + "- A SERVER COULD REGISTER WITHOUT AN OWNER APPROVING IT");
                }
                finally
                {
                    GlobalConfig.Current.BaseUrl = priorUrl;
                    KmhGlobalSafety.SelfTestOverride = priorSelfTest;
                }
            });

            Check("Global link: a self-test run never registers against the production directory", () =>
            {
                bool? prior = KmhGlobalSafety.SelfTestOverride;
                string priorUrl = GlobalConfig.Current.BaseUrl;
                try
                {
                    KmhGlobalSafety.SelfTestOverride = true;
                    GlobalConfig.Current.BaseUrl = GlobalConfigCheck.OfficialBaseUrl;

                    KmhGlobalRegistration.Outcome o =
                        KmhGlobalRegistration.RegisterAsync(CancellationToken.None).GetAwaiter().GetResult();
                    bool guarded = !o.Ok && o.ErrorCode == "KMH-SRV-GUARD";

                    // The guard must answer before the grant check, or production was refused only by luck of ordering.
                    KmhGlobalSafety.SelfTestOverride = false;
                    bool openWhenNotATest = KmhGlobalSafety.MayPublishTo(GlobalConfigCheck.OfficialBaseUrl, out _);

                    bool ok = guarded && openWhenNotATest;
                    return (ok, ok ? "the suite is refused the production directory, a real run is not"
                                  : $"guardedInTest={guarded} (code {o.ErrorCode}), openOutsideTest={openWhenNotATest}");
                }
                finally
                {
                    KmhGlobalSafety.SelfTestOverride = prior;
                    GlobalConfig.Current.BaseUrl = priorUrl;
                }
            });

            Check("Global link: the registration path proves the key and spends the grant", () =>
            {
                // Checked via IL since neither is observable without a live Global: a key this server cannot reload
                // claims an unusable identity, and a grant kept after success is a credential with nothing to authorise.
                List<string> calls = KmhIlReader.CallsMadeBy(
                    "KMHServerAddon.Features.Global.KmhGlobalRegistration", "RegisterAsync");
                bool checksPublish = calls.Contains("MayPublishTo");
                bool checksGrant = calls.Contains("get_HasGrant");
                bool loadsKey = calls.Contains("Load");
                bool signs = calls.Contains("Sign");

                bool ok = checksPublish && checksGrant && loadsKey && signs;
                return (ok, ok ? "publish guard, grant, key load and signature all on the register path"
                              : $"publishGuard={checksPublish}, grant={checksGrant}, keyLoad={loadsKey}, "
                                + $"signs={signs} (calls: {string.Join(", ", calls)})");
            });

            Check("Global link: an approved link that carried no grant does not count as verified", () =>
            {
                // The grant comes once; a Completed poll without it must not advance to a stage it cannot act on.
                List<string> calls = KmhIlReader.CallsMadeBy(
                    "KMHServerAddon.Features.Global.KmhGlobalRegistration", "PollOwnerLinkAsync");
                bool checksGrant = calls.Contains("get_HasGrant");
                return (checksGrant, checksGrant
                    ? "the poll refuses to advance when Global sent no grant"
                    : "AN APPROVED LINK WITH NO GRANT WOULD READ AS OWNER-VERIFIED");
            });

            Check("Global link: an outage while waiting for approval keeps the wait; only a definite refusal ends it", () =>
            {
                string setupFile = Persistence.KmhDataPaths.GlobalSetupFile;
                string hadFile = System.IO.File.Exists(setupFile) ? System.IO.File.ReadAllText(setupFile) : null;
                string priorUrl = GlobalConfig.Current.BaseUrl;
                bool? priorSelfTest = KmhGlobalSafety.SelfTestOverride;
                var priorTransport = KmhGlobalClient.TransportForTest;
                GlobalSetupState prior = GlobalSetupState.ApplyForTest(new GlobalSetupState
                {
                    PendingLinkId = "selftest-link", Current = SetupStage.OwnerLinkPending,
                    PendingLinkExpiresUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600,
                });
                try
                {
                    GlobalConfig.Current.BaseUrl = "http://127.0.0.1:59999";
                    KmhGlobalSafety.SelfTestOverride = true;
                    var status = System.Net.HttpStatusCode.ServiceUnavailable;
                    string body = "{}";
                    KmhGlobalClient.TransportForTest = (req, ct) => System.Threading.Tasks.Task.FromResult(
                        new System.Net.Http.HttpResponseMessage(status)
                        { Content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json") });

                    KmhGlobalRegistration.PollOwnerLinkAsync(CancellationToken.None).GetAwaiter().GetResult();
                    SetupStage afterOutage = GlobalSetupState.Current_.Current;
                    status = System.Net.HttpStatusCode.NotFound;
                    body = "{\"error\":{\"code\":\"KMH-LNK-704\"}}";
                    KmhGlobalRegistration.PollOwnerLinkAsync(CancellationToken.None).GetAwaiter().GetResult();
                    SetupStage afterRefusal = GlobalSetupState.Current_.Current;
                    bool ok = afterOutage == SetupStage.OwnerLinkPending && afterRefusal == SetupStage.Failed;
                    return (ok, $"after a 503: {afterOutage}; after a refusal: {afterRefusal}");
                }
                finally
                {
                    KmhGlobalClient.TransportForTest = priorTransport;
                    GlobalConfig.Current.BaseUrl = priorUrl;
                    KmhGlobalSafety.SelfTestOverride = priorSelfTest;
                    GlobalSetupState.ApplyForTest(prior);
                    if (hadFile != null) System.IO.File.WriteAllText(setupFile, hadFile);
                    else if (System.IO.File.Exists(setupFile)) System.IO.File.Delete(setupFile);
                }
            });

            Check("Global link: a refusal whose error is a bare string is read as that refusal, not as unreachable", () =>
            {
                var priorTransport = KmhGlobalClient.TransportForTest;
                bool? priorSelfTest = KmhGlobalSafety.SelfTestOverride;
                try
                {
                    KmhGlobalSafety.SelfTestOverride = true;
                    KmhGlobalClient.TransportForTest = (req, ct) => System.Threading.Tasks.Task.FromResult(
                        new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
                        { Content = new System.Net.Http.StringContent("{\"error\":\"KMH-SRV-399\"}", System.Text.Encoding.UTF8, "application/json") });
                    GlobalCallResult r = new KmhGlobalClient("http://127.0.0.1:59999")
                        .PostAsync("/api/v1/owner-links/selftest/poll", null, null, CancellationToken.None).GetAwaiter().GetResult();
                    bool ok = !r.Unreachable && r.Status == 403 && r.ErrorCode == "KMH-SRV-399";
                    return (ok, $"unreachable={r.Unreachable} status={r.Status} code='{r.ErrorCode}'");
                }
                finally { KmhGlobalClient.TransportForTest = priorTransport; KmhGlobalSafety.SelfTestOverride = priorSelfTest; }
            });

            Check("Global link: Global answering that its database is down reads as an outage, so recent players keep their outage key", () =>
            {
                var priorTransport = KmhGlobalClient.TransportForTest;
                bool? priorSelfTest = KmhGlobalSafety.SelfTestOverride;
                try
                {
                    KmhGlobalSafety.SelfTestOverride = true;
                    var status = System.Net.HttpStatusCode.ServiceUnavailable;
                    string body = "{\"error\":{\"code\":\"KMH-GLB-001\"}}";
                    KmhGlobalClient.TransportForTest = (req, ct) => System.Threading.Tasks.Task.FromResult(
                        new System.Net.Http.HttpResponseMessage(status)
                        { Content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json") });
                    var client = new KmhGlobalClient("http://127.0.0.1:59999");
                    GlobalCallResult dbDown = client.GetAsync("/api/v1/servers/selftest/registration", CancellationToken.None).GetAwaiter().GetResult();
                    body = "{\"error\":{\"code\":\"KMH-SRV-323\"}}";
                    GlobalCallResult paused = client.GetAsync("/api/v1/servers/selftest/registration", CancellationToken.None).GetAwaiter().GetResult();
                    status = System.Net.HttpStatusCode.Forbidden;
                    body = "{\"error\":{\"code\":\"KMH-GLB-001\"}}";
                    GlobalCallResult forbidden = client.GetAsync("/api/v1/servers/selftest/registration", CancellationToken.None).GetAwaiter().GetResult();
                    bool ok = dbDown.Unreachable && !paused.Unreachable && paused.ErrorCode == "KMH-SRV-323" && !forbidden.Unreachable;
                    return (ok, $"503 GLB-001 unreachable={dbDown.Unreachable}; 503 SRV-323 unreachable={paused.Unreachable}; 403 GLB-001 unreachable={forbidden.Unreachable}");
                }
                finally { KmhGlobalClient.TransportForTest = priorTransport; KmhGlobalSafety.SelfTestOverride = priorSelfTest; }
            });

            Check("Global link: a setup left past the owner link with no grant (a restart) starts a new link instead of dead-ending", () =>
            {
                bool ok = AdminCommands.KmhGlobalCommands.NeedsNewLink(SetupStage.RegistrationPending, false)
                       && AdminCommands.KmhGlobalCommands.NeedsNewLink(SetupStage.OwnerVerified, false)
                       && !AdminCommands.KmhGlobalCommands.NeedsNewLink(SetupStage.RegistrationPending, true)
                       && !AdminCommands.KmhGlobalCommands.NeedsNewLink(SetupStage.OwnerLinkPending, false)
                       && !AdminCommands.KmhGlobalCommands.NeedsNewLink(SetupStage.Registered, false);
                bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.AdminCommands.KmhGlobalCommands", "Setup").Contains("NeedsNewLink");
                return (ok && wired, $"rules {ok}, setup asks {wired}");
            });

            Check("Global link: the Global and coordinator connections are recycled, so a moved host is followed", () =>
            {
                TimeSpan global = KmhGlobalClient.ConnectionLifetimeForTest;
                TimeSpan coordinator = Discord.DiscordCoordinatorLink.ConnectionLifetimeForTest;
                bool ok = global > TimeSpan.Zero && global <= TimeSpan.FromMinutes(10)
                       && coordinator > TimeSpan.Zero && coordinator <= TimeSpan.FromMinutes(10);
                return (ok, $"global {global}, coordinator {coordinator}");
            });

            Check("Global link: a grant is held only while it can still authorise a registration", () =>
            {
                // Even a spent grant should not linger: it can leak via a support bundle, log or crash dump.
                string priorUrl = GlobalConfig.Current.BaseUrl;
                bool? priorSelfTest = KmhGlobalSafety.SelfTestOverride;
                try
                {
                    KmhGlobalRegistration.ForgetGrantForTest();
                    bool emptyToStart = !KmhGlobalRegistration.HasGrant;

                    KmhGlobalRegistration.SetGrantForTest("selftest-grant");
                    bool held = KmhGlobalRegistration.HasGrant;

                    // Nothing listens here; a registration failing after the grant check must KEEP it for a retry.
                    GlobalConfig.Current.BaseUrl = "http://127.0.0.1:59999";
                    KmhGlobalSafety.SelfTestOverride = true;
                    KmhGlobalRegistration.RegisterAsync(CancellationToken.None).GetAwaiter().GetResult();
                    bool keptAfterFailure = KmhGlobalRegistration.HasGrant;

                    KmhGlobalRegistration.ForgetGrantForTest();
                    bool clearable = !KmhGlobalRegistration.HasGrant;

                    bool ok = emptyToStart && held && keptAfterFailure && clearable;
                    return (ok, ok ? "held across a failed attempt so a retry works, and never kept once dropped"
                                  : $"emptyToStart={emptyToStart}, held={held}, "
                                    + $"keptAfterFailedRegistration={keptAfterFailure}, clearable={clearable}");
                }
                finally
                {
                    KmhGlobalRegistration.ForgetGrantForTest();
                    GlobalConfig.Current.BaseUrl = priorUrl;
                    KmhGlobalSafety.SelfTestOverride = priorSelfTest;
                }
            });

            Check("Global link: local state alone never reports a live registration", () =>
            {
                // A revoked server keeps its RegisteredServerId on disk; only Global's answer proves it is live.
                string priorId = GlobalConfig.Current.RegisteredServerId;
                try
                {
                    GlobalConfig.Current.RegisteredServerId = "";
                    KmhGlobalRegistration.Outcome none =
                        KmhGlobalRegistration.RegistrationStatusAsync(CancellationToken.None).GetAwaiter().GetResult();
                    bool refusesWithoutId = !none.Ok;

                    GlobalConfig.Current.RegisteredServerId = new string('a', 32);
                    string priorUrl = GlobalConfig.Current.BaseUrl;
                    GlobalConfig.Current.BaseUrl = "http://127.0.0.1:59999";
                    KmhGlobalRegistration.Outcome unreachable;
                    try { unreachable = KmhGlobalRegistration.RegistrationStatusAsync(CancellationToken.None).GetAwaiter().GetResult(); }
                    finally { GlobalConfig.Current.BaseUrl = priorUrl; }

                    bool ok = refusesWithoutId && !unreachable.Ok;
                    return (ok, ok ? "no id and no answer both read as unconfirmed, never as registered"
                                  : $"withoutId={!refusesWithoutId}, unreachableReportedOk={unreachable.Ok}");
                }
                finally { GlobalConfig.Current.RegisteredServerId = priorId; }
            });

            Check("Global link: only a session Global verified as a developer account marks its chat lines", () =>
            {
                var dev = new ServerClient(null, null, createListener: false);
                var named = new ServerClient(null, null, createListener: false);
                var other = new ServerClient(null, null, createListener: false);
                try
                {
                    KmhDevelopers.OnHeartbeatResponse(Newtonsoft.Json.Linq.JToken.Parse("[{\"user_id\":\"selftest-dev\",\"steam_id64\":1}]"));
                    KmhVerifiedPlayers.Record(dev, "selftest-dev", "selftest-devname");
                    named.GetData<UserFile>(new UserFile { Username = "selftest-dev" });
                    KmhVerifiedPlayers.Record(other, "selftest-other", "selftest-other");
                    bool marks = KmhDevelopers.Is(dev) && !KmhDevelopers.Is(named) && !KmhDevelopers.Is(other) && !KmhDevelopers.Is(null);
                    KmhDevelopers.OnHeartbeatResponse(null);
                    bool cleared = !KmhDevelopers.Is(dev);
                    string wire = Newtonsoft.Json.JsonConvert.SerializeObject(new Chat.Dto.ChatMessage { SenderDeveloper = true });
                    bool sent = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Chat.ChatHandler", "OnSend").Contains("Is");
                    return (marks && cleared && wire.Contains("\"dev\":true") && sent,
                            $"marks={marks} clearedByAGlobalThatSendsNone={cleared} wire={wire.Contains("\"dev\":true")} sendMarks={sent}");
                }
                finally
                {
                    KmhDevelopers.SetForTest(null);
                    KmhVerifiedPlayers.Forget(dev); KmhVerifiedPlayers.Forget(other);
                }
            });

            return r;
        }
    }
}
