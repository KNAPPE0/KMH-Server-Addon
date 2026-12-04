using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KMHServerAddon.Diagnostics;
using Newtonsoft.Json;

namespace KMHServerAddon.Features.Global
{
    internal sealed class DiagnosticsBody
    {
        [JsonProperty("server_id")]  public string ServerId { get; set; } = "";
        [JsonProperty("generation")] public int    Generation { get; set; } = 1;
        [JsonProperty("issued_at")]  public long   IssuedAtUnix { get; set; }
        [JsonProperty("nonce")]      public string Nonce { get; set; } = "";
        [JsonProperty("request_id")] public string RequestId { get; set; } = "";
        [JsonProperty("declined")]   public bool   Declined { get; set; }
        [JsonProperty("payload")]    public string Payload { get; set; } = "";
        [JsonProperty("signature")]  public string Signature { get; set; } = "";

        public byte[] Canonical() => KmhCanonicalPayload.For(KmhSigningDomains.Diagnostics)
            .Add(ServerId)
            .Add(Generation)
            .Add(IssuedAtUnix)
            .Add(Nonce)
            .Add(RequestId)
            .Add(Declined ? "1" : "0")
            .Add(Payload)
            .Build();
    }

    // Declined unless the owner opted in, and the "no" is sent explicitly so the request never waits forever.
    internal static class KmhDiagnosticsResponder
    {
        private static readonly object _lock = new object();
        private static string _answered = "", _inFlight = "", _announced = "";

        internal static Func<string, bool, Task<GlobalCallResult>> PostForTest;
        internal static Task LastSendForTest;

        public static void OnHeartbeatResponse(string requestId)
        {
            if (string.IsNullOrEmpty(requestId)) return;
            bool allowed = GlobalConfig.Current?.ShareDiagnostics == true;
            // The flag rides every beat until Global holds a reply: a lost reply is resent later, never two at once.
            lock (_lock)
            {
                if (string.Equals(requestId, _answered, StringComparison.Ordinal)
                    || string.Equals(requestId, _inFlight, StringComparison.Ordinal)) return;
                _inFlight = requestId;
                if (!string.Equals(requestId, _announced, StringComparison.Ordinal))
                {
                    _announced = requestId;
                    ServerLog.Warn(allowed
                        ? $"Global asked this server for a diagnostics snapshot; Global.ShareDiagnostics is on, so one was sent ({requestId})."
                        : $"Global asked this server for a diagnostics snapshot; Global.ShareDiagnostics is off, so it was declined ({requestId}).");
                }
            }

            LastSendForTest = Task.Run(() => SendAsync(requestId, allowed));
        }

        // A 404 means Global already holds an answer for this request.
        internal static bool Delivered(GlobalCallResult r) => r != null && (r.Ok || r.Status == 404);

        private static async Task SendAsync(string requestId, bool allowed)
        {
            bool delivered = false;
            try
            {
                if (PostForTest != null) { delivered = Delivered(await PostForTest(requestId, allowed).ConfigureAwait(false)); return; }

                GlobalConfig cfg = GlobalConfig.Current;
                DiagnosticsBody body = new DiagnosticsBody
                {
                    ServerId     = KmhServerIdentity.Id,
                    Generation   = cfg.SigningGeneration,
                    IssuedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Nonce        = Guid.NewGuid().ToString("N"),
                    RequestId    = requestId,
                    Declined     = !allowed,
                    Payload      = allowed ? Snapshot() : "",
                };
                body.Signature = KmhServerKey.Sign(body.Canonical());
                if (string.IsNullOrEmpty(body.Signature)) return;

                KmhGlobalClient client = new KmhGlobalClient(cfg.BaseUrl);
                GlobalCallResult r = await client.PostAsync("/api/v1/servers/diagnostics", body, null,
                                                            CancellationToken.None).ConfigureAwait(false);
                delivered = Delivered(r);
                if (!r.Ok) ServerLog.Verbose($"Global: diagnostics reply refused ({r.ErrorCode}).");
            }
            catch (Exception ex) { ServerLog.Verbose($"Global: diagnostics reply failed ({ex.GetType().Name})."); }
            finally
            {
                lock (_lock)
                {
                    if (delivered) _answered = requestId;
                    if (string.Equals(_inFlight, requestId, StringComparison.Ordinal)) _inFlight = "";
                }
            }
        }

        // Projected from the owner-readable status export so it cannot drift; DataFolder (an absolute local path)
        // and Leaders (player names) are deliberately left out.
        internal static string Snapshot()
        {
            Maintenance.KmhStatusExport.KmhStatus s = Maintenance.KmhStatusExport.Build();
            StringBuilder sb = new StringBuilder();

            Line(sb, "build", s.Build);
            Line(sb, "wire_version", s.WireVersion);
            Line(sb, "uptime_seconds", s.UptimeSeconds);
            Line(sb, "verified_clients", s.VerifiedClients);
            Line(sb, "players", s.Players);
            Line(sb, "guilds", s.Guilds);
            Line(sb, "linked_accounts", s.LinkedAccounts);
            Line(sb, "marketplace_listings", s.MarketplaceListings);
            Line(sb, "auctions", s.Auctions);
            Line(sb, "wants", s.Wants);
            Line(sb, "quests", s.Quests);
            Line(sb, "sites", s.Sites);
            Line(sb, "active_events", s.ActiveEvents);
            Line(sb, "mail_messages", s.MailMessages);
            Line(sb, "chat_messages", s.ChatMessages);
            Line(sb, "season", s.Season);
            Line(sb, "backups", s.Backups?.Count ?? 0);
            Line(sb, "disabled_features", string.Join(",", (s.DisabledFeatures ?? new System.Collections.Generic.List<string>()).ToArray()));
            Line(sb, "persistence_degraded", Persistence.JsonFileStore.AnyStoreUnwritable ? "yes" : "no");
            return sb.ToString();
        }

        // Must list exactly the keys Snapshot() writes, so the disclosure and the payload cannot disagree.
        internal static readonly string[] SnapshotFields =
        {
            "build", "wire_version", "uptime_seconds", "verified_clients", "players", "guilds",
            "linked_accounts", "marketplace_listings", "auctions", "wants", "quests", "sites",
            "active_events", "mail_messages", "chat_messages", "season", "backups",
            "disabled_features", "persistence_degraded",
        };

        private static void Line(StringBuilder sb, string key, object value)
            => sb.Append(key).Append('=').Append(value).Append('\n');

        internal static void ResetForTest()
        {
            lock (_lock) { _answered = ""; _inFlight = ""; _announced = ""; }
            PostForTest = null; LastSendForTest = null;
        }
    }
}
