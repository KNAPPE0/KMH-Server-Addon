using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Kmh.Discord.Wire;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Features.Global;
using Newtonsoft.Json;

namespace KMHServerAddon.Features.Discord
{
    // This process never opens a gateway; it dials out to the coordinator that holds the one connection.
    internal static class DiscordCoordinatorLink
    {
        private static readonly SocketsHttpHandler _handler = KmhGlobalClient.NewHandler();
        internal static TimeSpan ConnectionLifetimeForTest => _handler.PooledConnectionLifetime;
        private static readonly HttpClient Http = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(60) };

        private static CancellationTokenSource _cts;
        private static string _baseUrl = "";
        private static string _session = "";
        private static volatile bool _active;

        private static readonly ConcurrentQueue<KmhDiscordOutbound> _outbox = new ConcurrentQueue<KmhDiscordOutbound>();
        private static readonly ConcurrentQueue<KmhDiscordCommandResult> _results = new ConcurrentQueue<KmhDiscordCommandResult>();
        private static readonly ConcurrentDictionary<string, KmhDiscordCommandResult> _answered
            = new ConcurrentDictionary<string, KmhDiscordCommandResult>(StringComparer.Ordinal);
        private static readonly ConcurrentQueue<string> _answeredOrder = new ConcurrentQueue<string>();

        private const int MaxOutbox = 512;
        private const int MaxAnswered = 256;

        public static bool Active => _active;
        public static ulong BotUserId { get; private set; }
        public static string Alias { get; private set; } = "";

        // Set from the coordinator's reply: an owner running in coordinator mode never writes channel ids locally.
        public static Dictionary<string, ulong> Channels { get; private set; }
            = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);

        public static string Describe()
        {
            if (!_active) return "coordinator mode: not connected";
            return $"coordinator mode: {Alias} via {_baseUrl} (bot {BotUserId})";
        }

        public static void Start(DiscordConfig cfg)
        {
            Stop();
            _baseUrl = (cfg?.Coordinator?.Url ?? "").TrimEnd('/');
            if (_baseUrl.Length == 0)
            {
                ServerLog.Warn("Discord: coordinator mode is on but Coordinator.Url is empty - Discord is off for this server");
                return;
            }
            if (!TrustedCoordinatorUrl(_baseUrl))
            {
                ServerLog.Warn("Discord: Coordinator.Url must be https, or http on this machine (localhost) - Discord is off for this server");
                _baseUrl = "";
                return;
            }

            _cts = new CancellationTokenSource();
            CancellationToken ct = _cts.Token;
            Task.Run(() => RunAsync(cfg, ct), ct);
            Task.Run(() => SendLoopAsync(ct), ct);
        }

        // Sends get their own loop; behind the 25 s long poll, posts wait and the outbox overflows.
        private static readonly SemaphoreSlim _wake = new SemaphoreSlim(0, 1);
        private static long _droppedOut;
        internal static long DroppedForTest => Interlocked.Read(ref _droppedOut);

        private static void Wake()
        {
            try { if (_wake.CurrentCount == 0) _wake.Release(); } catch (SemaphoreFullException) { }
        }

        // Our own stop only: HttpClient reports its timeout as a cancellation too, and that must back off and retry.
        internal static bool IsShutdown(Exception ex, CancellationToken ct) => ex is OperationCanceledException && ct.IsCancellationRequested;

        private static async Task SendLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await _wake.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                    if (_session.Length == 0) continue;
                    while (await FlushAsync(ct).ConfigureAwait(false)) { }
                }
                catch (Exception ex) when (IsShutdown(ex, ct)) { return; }
                catch (Exception ex)
                {
                    ServerLog.Verbose($"Discord: coordinator send failed: {ex.Message}");
                    try { await Task.Delay(2000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                }
            }
        }

        // Past its timeout the coordinator has already answered, so a late run could act twice.
        internal static bool Expired(KmhDiscordCommandRequest req, long nowUnix) => req != null && req.ExpiresAtUnix > 0 && nowUnix > req.ExpiresAtUnix;

        // Its replies carry commands with admin flags and channel ids, so plain http is only trusted when it never leaves the host.
        internal static bool TrustedCoordinatorUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri u)) return false;
            if (u.Scheme == Uri.UriSchemeHttps) return true;
            return u.Scheme == Uri.UriSchemeHttp && u.IsLoopback;
        }

        public static void Stop()
        {
            try { _cts?.Cancel(); } catch (Exception) { }
            _cts = null;
            _active = false;
            _session = "";
        }

        private static async Task RunAsync(DiscordConfig cfg, CancellationToken ct)
        {
            int backoffSeconds = 5;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    bool linked = _session.Length > 0 || await RegisterAsync(ct).ConfigureAwait(false);
                    if (linked)
                    {
                        Wake();
                        if (await PollAsync(ct).ConfigureAwait(false)) { backoffSeconds = 5; continue; }
                    }
                    // A refused poll re-registers, but not at once: a register that works while polls fail would spin.
                    await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), ct).ConfigureAwait(false);
                    backoffSeconds = Math.Min(backoffSeconds * 2, 120);
                }
                catch (Exception ex) when (IsShutdown(ex, ct)) { return; }
                catch (Exception ex)
                {
                    ServerLog.Warn($"Discord: coordinator link error: {ex.Message}");
                    _active = false;
                    _session = "";
                    try { await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    backoffSeconds = Math.Min(backoffSeconds * 2, 120);
                }
            }
        }

        private static async Task<bool> RegisterAsync(CancellationToken ct)
        {
            string nonce = KmhDiscordAuth.NewNonce();
            long issued = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string serverId = KmhDiscordIdentity.ServerId;
            long generation = GlobalConfig.Current?.SigningGeneration ?? 1;

            KmhDiscordRegisterRequest req = new KmhDiscordRegisterRequest
            {
                ServerId = serverId,
                Generation = generation,
                InstanceId = KmhDiscordIdentity.InstanceId,
                DisplayName = KmhDiscordIdentity.DisplayName,
                KmhVersion = KmhVersion.Build,
                Capabilities = Capabilities(),
                Nonce = nonce,
                IssuedAtUnix = issued,
            };
            req.Signature = KmhServerKey.Sign(
                KmhDiscordAuth.Canonical(serverId, generation, req.InstanceId, nonce, issued));

            if (req.Signature.Length == 0)
            {
                ServerLog.Warn("Discord: no Global signing key yet - run `kmh global setup` before coordinator mode");
                return false;
            }

            KmhDiscordRegisterResponse res = await PostAsync<KmhDiscordRegisterResponse>(
                "/v1/register", req, authed: false, ct).ConfigureAwait(false);

            if (res == null || !res.Ok)
            {
                ServerLog.Warn($"Discord: coordinator refused registration ({res?.Error ?? "no answer"})");
                return false;
            }

            _session = res.SessionToken ?? "";
            BotUserId = res.BotUserId;
            Alias = res.Alias ?? "";
            Channels = new Dictionary<string, ulong>(res.Channels ?? new Dictionary<string, ulong>(),
                                                     StringComparer.OrdinalIgnoreCase);
            _active = _session.Length > 0;
            ServerLog.Info($"Discord: {Describe()}");
            return _active;
        }

        private static List<string> Capabilities()
        {
            DiscordConfig cfg = DiscordBridge.Config;
            List<string> caps = new List<string>
            {
                KmhDiscordCapability.Status,
                KmhDiscordCapability.Players,
                KmhDiscordCapability.Leaderboard,
                KmhDiscordCapability.Marketplace,
                KmhDiscordCapability.Sites,
                KmhDiscordCapability.Announcements,
                KmhDiscordCapability.ChatRelay,
                KmhDiscordCapability.Moderation,
            };
            if (cfg?.AllowConsoleCommands == true) caps.Add(KmhDiscordCapability.Console);
            return caps;
        }

        public static void Enqueue(KmhDiscordOutbound op)
        {
            if (op == null) return;
            _outbox.Enqueue(op);
            int dropped = 0;
            while (_outbox.Count > MaxOutbox && _outbox.TryDequeue(out _)) dropped++;
            if (dropped > 0)
            {
                long total = Interlocked.Add(ref _droppedOut, dropped);
                if (KmhLogThrottle.Allow("discord.coordinator.dropped", TimeSpan.FromMinutes(1), DateTime.UtcNow.Ticks, out _))
                    ServerLog.Warn($"Discord: the coordinator outbox is full - {total} post(s) dropped since start. Posts are made faster than the coordinator takes them.");
            }
            Wake();
        }

        internal static void ClearOutboxForTest() { while (_outbox.TryDequeue(out _)) { } }
        internal static int OutboxCountForTest => _outbox.Count;
        internal static void SetChannelsForTest(Dictionary<string, ulong> channels) => Channels = channels;

        public static string RoleForChannel(ulong channelId)
        {
            foreach (KeyValuePair<string, ulong> kv in Channels)
                if (kv.Value == channelId) return kv.Key;
            return "";
        }

        private static int _lastPlayers = -1;
        private static DateTime _lastPresenceAt = DateTime.MinValue;

        private static void QueuePresence()
        {
            int count = 0;
            foreach (TCPNetwork.ServerClient c in Network.ServerClients.Keys)
                if (c?.IsVerified == true) count++;

            // The coordinator aggregates the fleet, so only a real change is worth a call.
            if (count == _lastPlayers && DateTime.UtcNow - _lastPresenceAt < TimeSpan.FromMinutes(2)) return;
            _lastPlayers = count;
            _lastPresenceAt = DateTime.UtcNow;
            Enqueue(new KmhDiscordOutbound { Op = KmhDiscordOp.Presence, Players = count });
        }

        internal sealed class Held<T> { internal readonly List<T> Items = new List<T>(); internal int Refusals; }
        internal const int MaxRefusals = 5;
        private static readonly Held<KmhDiscordCommandResult> _heldAnswers = new Held<KmhDiscordCommandResult>();
        private static readonly Held<KmhDiscordOutbound> _heldOps = new Held<KmhDiscordOutbound>();

        // Answers first, so a slow post never pushes a result past the coordinator's window.
        private static async Task<bool> FlushAsync(CancellationToken ct)
        {
            QueuePresence();
            int answers = await SendHeldAsync(_heldAnswers, _results, "answer(s)", async b => await PostAsync<object>("/v1/results", b, authed: true, ct).ConfigureAwait(false) != null).ConfigureAwait(false);
            if (answers < 0) return false;
            int ops = await SendHeldAsync(_heldOps, _outbox, "post(s)", async b =>
            {
                List<KmhDiscordOutboundResult> done = await PostAsync<List<KmhDiscordOutboundResult>>("/v1/outbound", b, authed: true, ct).ConfigureAwait(false);
                if (done == null) return false;
                Settle(b, done);
                return true;
            }).ConfigureAwait(false);
            return ops >= 0 && answers + ops > 0;
        }

        private static readonly ConcurrentDictionary<KmhDiscordOutbound, TaskCompletionSource<ulong>> _awaitingId
            = new ConcurrentDictionary<KmhDiscordOutbound, TaskCompletionSource<ulong>>();

        // The coordinator answers a post with its message id, so a live board edits that message next time.
        internal static Task<ulong> EnqueueForId(KmhDiscordOutbound op)
        {
            TaskCompletionSource<ulong> tcs = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
            _awaitingId[op] = tcs;
            Enqueue(op);
            return tcs.Task;
        }

        internal static void ForgetId(KmhDiscordOutbound op) => _awaitingId.TryRemove(op, out _);

        // A message that is gone reads 0, so the board posts afresh; any other refusal keeps the id it had.
        internal static void Settle(List<KmhDiscordOutbound> sent, List<KmhDiscordOutboundResult> results)
        {
            for (int i = 0; i < sent.Count; i++)
            {
                if (!_awaitingId.TryRemove(sent[i], out TaskCompletionSource<ulong> tcs)) continue;
                KmhDiscordOutboundResult r = i < results.Count ? results[i] : null;
                tcs.TrySetResult(r?.Ok == true ? (r.MessageId != 0 ? r.MessageId : sent[i].MessageId)
                               : r?.Error == KmhDiscordError.MessageGone ? 0 : sent[i].MessageId);
            }
        }

        // A batch leaves the link only once the coordinator took it: a failed post (-1) is resent first, in order.
        // A network throw keeps it indefinitely; a batch refused MaxRefusals times running is dropped, not a poison pill.
        internal static async Task<int> SendHeldAsync<T>(Held<T> held, ConcurrentQueue<T> queue, string what, Func<List<T>, Task<bool>> post)
        {
            while (held.Items.Count < 32 && queue.TryDequeue(out T item)) held.Items.Add(item);
            if (held.Items.Count == 0) return 0;
            if (await post(held.Items).ConfigureAwait(false))
            {
                int n = held.Items.Count;
                held.Items.Clear();
                held.Refusals = 0;
                return n;
            }
            if (++held.Refusals >= MaxRefusals)
            {
                ServerLog.Warn($"Discord: the coordinator refused {held.Items.Count} {what} {MaxRefusals} times running - dropped.");
                held.Items.Clear();
                held.Refusals = 0;
            }
            return -1;
        }

        private sealed class EventBatch
        {
            [JsonProperty("events")]  public List<KmhDiscordInbound> Events { get; set; }
            [JsonProperty("dropped")] public long Dropped { get; set; }
        }

        private static long _reportedDropped;

        private static async Task<bool> PollAsync(CancellationToken ct)
        {
            EventBatch batch = await GetAsync<EventBatch>("/v1/events?wait=25", ct).ConfigureAwait(false);
            if (batch == null) { _session = ""; _active = false; return false; }

            if (batch.Dropped > _reportedDropped)
            {
                ServerLog.Warn($"Discord: coordinator dropped {batch.Dropped - _reportedDropped} queued event(s) for this server");
                _reportedDropped = batch.Dropped;
            }

            foreach (KmhDiscordInbound ev in batch.Events ?? new List<KmhDiscordInbound>())
                await DispatchAsync(ev).ConfigureAwait(false);
            return true;
        }

        private static async Task DispatchAsync(KmhDiscordInbound ev)
        {
            try
            {
                switch (ev.Kind)
                {
                    case KmhDiscordInboundKind.Command:   await OnCommand(ev).ConfigureAwait(false); return;
                    case KmhDiscordInboundKind.Component: await OnComponent(ev).ConfigureAwait(false); return;
                    default: await DiscordBridge.OnCoordinatorEvent(ev).ConfigureAwait(false); return;
                }
            }
            catch (Exception ex) { ServerLog.Error($"Discord: coordinator event {ev.Kind} threw", ex); }
        }

        // A coordinator retry must not run a mutating command twice, so an answered request id replays its answer.
        private static async Task OnCommand(KmhDiscordInbound ev)
        {
            KmhDiscordCommandRequest req = ev.Command;
            if (req == null || string.IsNullOrEmpty(req.RequestId)) return;

            if (_answered.TryGetValue(req.RequestId, out KmhDiscordCommandResult already))
            {
                _results.Enqueue(already);
                Wake();
                return;
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            bool expired = Expired(req, now);
            // Two clocks decide this; a server clock running fast refuses every command, so say how far apart they look.
            if (expired) Diagnostics.ServerLog.Warn($"Discord: /kmh {req.Path} arrived {now - req.IssuedAtUnix}s after the coordinator issued it (it waits {req.ExpiresAtUnix - req.IssuedAtUnix}s) - refused. If every command is refused, check this server's clock.");
            KmhDiscordCommandResult result = expired
                ? KmhDiscordCommandResult.Error("That request reached this server after Discord stopped waiting, so nothing was run - try again.")
                : await DiscordSlashCommands.ExecuteAsync(req).ConfigureAwait(false);
            result.RequestId = req.RequestId;
            Remember(req.RequestId, result);
            _results.Enqueue(result);
            Wake();
        }

        private static async Task OnComponent(KmhDiscordInbound ev)
        {
            string id = ev.InteractionId ?? "";
            if (id.Length == 0) return;
            if (_answered.TryGetValue(id, out KmhDiscordCommandResult already)) { _results.Enqueue(already); Wake(); return; }

            List<string> lines = new List<string>();
            KmhDiscordInteraction interaction = new KmhDiscordInteraction
            {
                CustomId = ev.CustomId ?? "",
                ChannelId = ev.ChannelId,
                GuildId = ev.GuildId,
                User = new KmhDiscordUser { Id = ev.AuthorId, Username = ev.AuthorName, Display = ev.AuthorDisplay },
            };
            // The coordinator already deferred, so every line the handler produces is collected into one answer.
            interaction.Responder = (text, _) => { lines.Add(text); return Task.CompletedTask; };
            interaction.Deferrer = () => Task.CompletedTask;
            interaction.FollowupResponder = (text, _) => { lines.Add(text); return Task.CompletedTask; };

            await DiscordBuyButton.OnInteraction(interaction).ConfigureAwait(false);

            KmhDiscordCommandResult result = KmhDiscordCommandResult.Text(
                lines.Count == 0 ? "(no answer)" : string.Join("\n", lines), ephemeral: true);
            result.RequestId = id;
            Remember(id, result);
            _results.Enqueue(result);
            Wake();
        }

        private static void Remember(string id, KmhDiscordCommandResult result)
        {
            _answered[id] = result;
            _answeredOrder.Enqueue(id);
            while (_answeredOrder.Count > MaxAnswered && _answeredOrder.TryDequeue(out string old))
                _answered.TryRemove(old, out _);
        }

        private static async Task<T> PostAsync<T>(string path, object body, bool authed, CancellationToken ct) where T : class
        {
            using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, _baseUrl + path)
            {
                Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json"),
            };
            if (authed) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session);

            using HttpResponseMessage res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            string text = await ReadAsync(res, ct).ConfigureAwait(false);
            if (res.StatusCode == System.Net.HttpStatusCode.Unauthorized
             || res.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                _session = "";
                _active = false;
                return null;
            }
            if (!res.IsSuccessStatusCode || text == null) return null;
            try { return JsonConvert.DeserializeObject<T>(text); } catch (Exception) { return null; }
        }

        // The coordinator's answers are small; anything larger or slower is a broken peer, read no further.
        private const int MaxResponseBytes = 1024 * 1024;
        private static readonly TimeSpan BodyTimeout = TimeSpan.FromSeconds(30);

        private static async Task<string> ReadAsync(HttpResponseMessage res, CancellationToken ct)
            => (await KMHServerAddon.Util.KmhBoundedHttp.ReadTextAsync(res, MaxResponseBytes, BodyTimeout, ct).ConfigureAwait(false)).Text;

        private static async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class
        {
            using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, _baseUrl + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session);
            using HttpResponseMessage res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            string text = await ReadAsync(res, ct).ConfigureAwait(false);
            if (text == null) return null;
            try { return JsonConvert.DeserializeObject<T>(text); } catch (Exception) { return null; }
        }
    }
}
