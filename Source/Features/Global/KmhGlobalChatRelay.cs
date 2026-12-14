using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Util;

namespace KMHServerAddon.Features.Global
{
    // Relays bridged Discord lines; Global charges them to the owner's account, so the owner stays answerable.
    internal static class KmhGlobalChatRelay
    {
        // Global takes 5 lines per owner in any 10 s, so a burst sent faster loses every line past the fifth.
        private const int    MaxQueued = 100;
        internal const int   PaceMs    = 2100;
        private const int    MaxBody   = 500;

        // Global relays only for a server it granted; until it is asked again the channel stays KmhChat's.
        private const string NotPermitted = "KMH-GCH-908";
        private static readonly TimeSpan RefusalHold = TimeSpan.FromMinutes(10);
        private static long _refusedUntilTicks;

        internal static bool HeldByRefusal => DateTime.UtcNow.Ticks < Interlocked.Read(ref _refusedUntilTicks);

        private static void NoteRefusal(GlobalCallResult r)
        {
            if (r == null || r.ErrorCode != NotPermitted) return;
            if (Interlocked.Exchange(ref _refusedUntilTicks, DateTime.UtcNow.Add(RefusalHold).Ticks) == 0)
                ServerLog.Warn("Global chat relay: Global has not granted this server world chat relay (KMH-GCH-908) - "
                             + "the world chat channel is left to KmhChat, and Global is asked again every 10 minutes.");
        }

        private struct Pending { public string Name; public string Body; public string Source; }

        private static readonly object _lock = new object();
        private static readonly Queue<Pending> _queue = new Queue<Pending>();
        private static bool _draining;
        private static int  _dropped;

        // Unanswered: the same signed request again, so one that did land is refused as a replay. A 5xx: signed afresh.
        internal static int[] RetryDelaysMs = { 5000, 20000 };
        private static int _lost, _generation;

        internal enum Outcome { Done, SameAgain, Resign }

        internal static Outcome Classify(GlobalCallResult r)
        {
            if (r == null || r.Unreachable) return Outcome.SameAgain;
            if (r.Ok) return Outcome.Done;
            return r.Status >= 500 ? Outcome.Resign : Outcome.Done;
        }

        public static bool Available
        {
            get
            {
                GlobalConfig cfg = GlobalConfig.Current;
                return cfg != null && cfg.Enabled
                    && GlobalSetupState.Current_.IsOwnerRegistered
                    && !string.IsNullOrEmpty(KmhServerIdentity.Id)
                    && !HeldByRefusal;
            }
        }

        public static void Send(string displayName, string body, string source)
        {
            if (!Available) return;
            string text = (body ?? "").Trim();
            if (text.Length == 0) return;
            text = KmhSafe.Cap(text, MaxBody);

            bool start = false;
            lock (_lock)
            {
                while (_queue.Count >= MaxQueued) { _queue.Dequeue(); _dropped++; }
                _queue.Enqueue(new Pending { Name = displayName ?? "", Body = text, Source = source });
                if (!_draining) { _draining = true; start = true; }
            }
            if (start) Task.Run(DrainAsync);
        }

        private static async Task DrainAsync()
        {
            try
            {
                while (true)
                {
                    Pending next;
                    lock (_lock)
                    {
                        if (_queue.Count == 0) { _draining = false; return; }
                        next = _queue.Dequeue();
                        if (_dropped > 0)
                        {
                            ServerLog.Warn($"Global chat relay: dropped {_dropped} queued line(s) under load.");
                            _dropped = 0;
                        }
                    }

                    await PostAsync(next).ConfigureAwait(false);
                    await Task.Delay(PaceMs).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                lock (_lock) _draining = false;
                ServerLog.Warn($"Global chat relay: drain stopped ({ex.GetType().Name}).");
            }
        }

        private static async Task PostAsync(Pending p)
        {
            int generation = Volatile.Read(ref _generation);
            ChatRelayBody body = null;
            GlobalCallResult r = null;
            for (int attempt = 0; ; attempt++)
            {
                GlobalConfig cfg = GlobalConfig.Current;
                try
                {
                    if (body == null)
                    {
                        body = new ChatRelayBody
                        {
                            ServerId     = KmhServerIdentity.Id,
                            Generation   = cfg.SigningGeneration,
                            IssuedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                            Nonce        = Guid.NewGuid().ToString("N"),
                            DisplayName  = p.Name ?? "",
                            Body         = p.Body,
                            Source       = p.Source,
                        };
                        body.Signature = KmhServerKey.Sign(body.Canonical());
                        if (string.IsNullOrEmpty(body.Signature)) return;
                    }
                    r = await new KmhGlobalClient(cfg.BaseUrl).PostAsync("/api/v1/chat/global/relay", body, null, CancellationToken.None)
                                                              .ConfigureAwait(false);
                }
                catch (Exception ex) { r = null; ServerLog.Verbose($"Global chat relay: post failed ({ex.GetType().Name})."); }

                Outcome o = Classify(r);
                if (o == Outcome.Done) break;
                int[] delays = RetryDelaysMs;
                if (Volatile.Read(ref _generation) != generation || !KmhGlobalSafety.MayContact(cfg?.BaseUrl, out _)) return;
                // Already known to be down: one try per line, so the queue keeps moving until Global is back.
                if (attempt >= delays.Length || Volatile.Read(ref _lost) > 0)
                {
                    if (Interlocked.Increment(ref _lost) == 1)
                        ServerLog.Warn($"Global chat relay: Global did not take a line after {attempt + 1} tries "
                                     + $"({(r == null ? "error" : r.Unreachable ? r.ErrorCode : "HTTP " + r.Status)}); lines are not reaching Global Chat until it does.");
                    return;
                }
                if (o == Outcome.Resign) body = null;
                await Task.Delay(delays[attempt]).ConfigureAwait(false);
            }

            if (r.Ok)
            {
                int lost = Interlocked.Exchange(ref _lost, 0);
                if (lost > 0) ServerLog.Info($"Global chat relay: Global takes lines again; {lost} line(s) did not reach it.");
                return;
            }
            // Never retried: a retry of a filtered line is the same line arriving again.
            NoteRefusal(r);
            ServerLog.Verbose($"Global chat relay: refused ({r.ErrorCode}).");
        }

        public static async Task<List<WorldChatLine>> RecentAsync(int limit, CancellationToken ct)
        {
            if (!Available) return null;
            try
            {
                GlobalConfig cfg = GlobalConfig.Current;
                ChatRelayReadBody body = new ChatRelayReadBody
                {
                    ServerId     = KmhServerIdentity.Id,
                    Generation   = cfg.SigningGeneration,
                    IssuedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Nonce        = Guid.NewGuid().ToString("N"),
                    Limit        = limit,
                };
                body.Signature = KmhServerKey.Sign(body.Canonical());
                if (string.IsNullOrEmpty(body.Signature)) return null;

                KmhGlobalClient client = new KmhGlobalClient(cfg.BaseUrl);
                GlobalCallResult r = await client.PostAsync("/api/v1/chat/global/relay/recent", body, null, ct)
                                                 .ConfigureAwait(false);
                if (!r.Ok) NoteRefusal(r);
                if (!r.Ok || r.Body == null) return null;

                List<WorldChatLine> lines = new List<WorldChatLine>();
                Newtonsoft.Json.Linq.JArray rows = r.Body["messages"] as Newtonsoft.Json.Linq.JArray;
                if (rows == null) return lines;
                foreach (Newtonsoft.Json.Linq.JToken t in rows)
                {
                    Newtonsoft.Json.Linq.JObject o = t as Newtonsoft.Json.Linq.JObject;
                    if (o == null) continue;
                    lines.Add(new WorldChatLine
                    {
                        MessageId        = (string)o["message_id"] ?? "",
                        Username         = (string)o["username"] ?? "",
                        Body             = (string)o["body"] ?? "",
                        OriginServerId   = (string)o["origin_server_id"] ?? "",
                        OriginServerName = (string)o["origin_server_name"] ?? "",
                        RelaySource      = (string)o["relay_source"] ?? "",
                    });
                }
                return lines;
            }
            catch (Exception ex)
            {
                ServerLog.Verbose($"Global chat relay: read failed ({ex.GetType().Name}).");
                return null;
            }
        }

        internal static void ClearForTest()
        {
            lock (_lock) { _queue.Clear(); _dropped = 0; _draining = false; }
            Interlocked.Exchange(ref _refusedUntilTicks, 0);
            Interlocked.Exchange(ref _lost, 0);
            Interlocked.Increment(ref _generation);
        }
    }

    internal sealed class WorldChatLine
    {
        public string MessageId        = "";
        public string Username         = "";
        public string Body             = "";
        public string OriginServerId   = "";
        public string OriginServerName = "";
        public string RelaySource      = "";
    }
}
