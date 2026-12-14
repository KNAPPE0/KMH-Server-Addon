using System;
using System.Collections.Generic;
using KMHServerAddon.Diagnostics;
using SR = KMHServerAddon.Features.Transport.KmhApiServer.SendResult;

namespace KMHServerAddon.SubProtocol
{
    // A handler must take identity from ServerClient.UserFile.Username, never from an envelope field.
    public static class KmhRouter
    {
        // Read on network threads while an extension may still register, so the table must be safe to write concurrently.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Action<ServerClient, KmhEnvelope>> Handlers
            = new System.Collections.Concurrent.ConcurrentDictionary<string, Action<ServerClient, KmhEnvelope>>();

        // Well above the 512-char chat limit a feature payload needs, but still short of a multi-MB envelope.
        public const int MaxEnvelopeBytes = 64 * 1024;

        public static void RegisterHandler(string kind, Action<ServerClient, KmhEnvelope> handler)
        {
            if (string.IsNullOrEmpty(kind))
            {
                ServerLog.Warn("RegisterHandler called with null/empty kind");
                return;
            }
            // A duplicate means a double-register bug or an extension past the SDK guard, so the owner sees it.
            if (Handlers.ContainsKey(kind))
                ServerLog.Warn($"Handler for kind '{kind}' is being overwritten - previous registration replaced");
            Handlers[kind] = handler;
            ServerLog.Verbose($"Registered handler '{kind}'");
        }

        public static bool IsRegistered(string kind)
            => !string.IsNullOrEmpty(kind) && Handlers.ContainsKey(kind);

        internal static List<string> HandlerKindsForTest() => new List<string>(Handlers.Keys);

        internal static void InvokeHandlerForTest(string kind, ServerClient client, KmhEnvelope env)
        {
            if (Handlers.TryGetValue(kind, out Action<ServerClient, KmhEnvelope> run)) run(client, env);
        }

        // Never throws, or one bad message would take down the whole chat pipeline.
        public static void HandleInbound(ServerClient client, PKT_Chat pkt)
        {
            if (pkt == null || string.IsNullOrEmpty(pkt.Message)) return;
            if (pkt.Message.Length > MaxEnvelopeBytes)
            {
                if (MayLog(client, "oversized"))
                    ServerLog.Warn(
                        $"Dropping oversized envelope from {client?.GetData<UserFile>()?.Username ?? "?"} " +
                        $"({pkt.Message.Length} > {MaxEnvelopeBytes} bytes)");
                return;
            }

            KmhEnvelope env = KmhEnvelope.TryParse(pkt.Message);
            if (env == null || string.IsNullOrEmpty(env.Kind))
            {
                if (MayLog(client, "malformed")) ServerLog.Warn($"Malformed envelope from {client?.GetData<UserFile>()?.Username ?? "?"}");
                return;
            }
            HandleInbound(client, env, overChat: true);
        }

        // KmhRateWindow is not self-synchronizing, so both windows are locked.
        public const int MaxInboundPerWindow  = 120;
        public const int InboundWindowSeconds = 10;
        private static readonly object _inboundLock = new object();
        private static readonly Util.KmhRateWindow _inbound    = new Util.KmhRateWindow();
        private static readonly Util.KmhRateWindow _floodLog   = new Util.KmhRateWindow();

        // One line per sender and reason per 30 s, so bad traffic is not also a disk-log flood.
        internal static bool MayLog(ServerClient client, string reason)
        {
            string who = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(who)) who = "conn#" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(client);
            lock (_inboundLock) return _floodLog.Allow(who + "|log|" + reason, DateTime.UtcNow.Ticks, 1, 30);
        }

        // Named and pinned by a test, because a third exemption would hand a client an uncapped channel.
        internal static bool CountsTowardInboundCap(string kind)
            => !string.IsNullOrEmpty(kind)
            && kind != KmhProtocol.Kind.Ping
            && kind != KmhProtocol.Kind.HelloAck;

        // The exempt kinds still answer, so they get their own cap, well clear of the client's 15s heartbeat.
        public const int MaxHandshakePerWindow  = 12;
        public const int HandshakeWindowSeconds = 60;
        private static readonly Util.KmhRateWindow _handshake = new Util.KmhRateWindow();

        private static bool AllowHandshake(ServerClient client)
        {
            string who = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(who)) return false;   // no identity, so nothing to meter it by
            lock (_inboundLock)
                return _handshake.Allow(who, DateTime.UtcNow.Ticks, MaxHandshakePerWindow, HandshakeWindowSeconds);
        }

        // One window per traffic class per user, so bulk transfers cannot starve admission and acks, nor hit chat's cap.
        private static readonly Util.KmhRateWindow _control    = new Util.KmhRateWindow();
        private static readonly Util.KmhRateWindow _background = new Util.KmhRateWindow();
        private static readonly Util.KmhRateWindow _bulk       = new Util.KmhRateWindow();

        internal static bool AllowInboundForTest(ServerClient client, string kind) => AllowInbound(client, kind);

        // Metered like the envelope a state-changing chat command stands in for.
        internal static bool AllowChatCommand(ServerClient client) => AllowInbound(client, KmhProtocol.Kind.GuildInvite);
        internal static bool AllowHandshakeForTest(ServerClient client) => AllowHandshake(client);
        internal static bool AllowFragmentForTest(ServerClient client) => AllowFragment(client);
        internal static void AddAssemblerForTest(ServerClient client) { lock (_assemblers) _assemblers[client] = new KmhFragments.Assembler(); }

        private static bool AllowInbound(ServerClient client, string kind)
        {
            string who = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(who)) return false;   // no identity, so nothing to meter it by
            long now = DateTime.UtcNow.Ticks;
            TrafficClass tc = KmhTrafficClass.Effective(kind, who);
            int limit = KmhTrafficClass.LimitFor(tc);

            lock (_inboundLock)
            {
                Util.KmhRateWindow window = tc switch
                {
                    TrafficClass.Control    => _control,
                    TrafficClass.Background => _background,
                    TrafficClass.Bulk       => _bulk,
                    _                       => _inbound,
                };
                if (window.Allow(who, now, limit, KmhTrafficClass.WindowSeconds)) return true;
                // Aggregated: one line per user per 30s, so a flood cannot also be a disk-log flood.
                if (_floodLog.Allow(who + ":" + tc, now, 1, 30))
                    ServerLog.Warn($"Inbound flood from {who} on {tc}: over {limit} msgs/{KmhTrafficClass.WindowSeconds}s - dropping until it settles.");
            }
            return false;
        }

        // One per session, so no other connection can consume this one's budget or hand it a half-assembled envelope.
        private static readonly Dictionary<ServerClient, KmhFragments.Assembler> _assemblers =
            new Dictionary<ServerClient, KmhFragments.Assembler>();

        public static void ForgetPeer(ServerClient client)
        {
            if (client == null) return;
            lock (_assemblers) _assemblers.Remove(client);
        }

        // Well above an 8 MB transfer every ten seconds, and far below what would pin a CPU on hashing and parsing.
        internal const int MaxFragmentsPerWindow = 600;
        private static readonly Util.KmhRateWindow _fragments = new Util.KmhRateWindow();

        private static bool AllowFragment(ServerClient client)
        {
            string who = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(who)) return false;
            long now = DateTime.UtcNow.Ticks;
            lock (_inboundLock)
            {
                if (_fragments.Allow(who, now, MaxFragmentsPerWindow, KmhTrafficClass.WindowSeconds)) return true;
                if (_floodLog.Allow(who + ":fragments", now, 1, 30))
                    ServerLog.Warn($"Inbound fragment flood from {who}: over {MaxFragmentsPerWindow} chunks/{KmhTrafficClass.WindowSeconds}s - dropping until it settles.");
            }
            return false;
        }

        // Run by the sweeper: a transfer left unfinished frees its buffers after its timeout, not at the next chunk.
        internal static int SweepFragments()
        {
            int dropped = 0;
            lock (_assemblers)
                foreach (ServerClient c in new List<ServerClient>(_assemblers.Keys))
                {
                    if (!IsLive(c)) { _assemblers.Remove(c); continue; }
                    dropped += _assemblers[c].PruneExpired();
                }
            return dropped;
        }

        internal static int AssemblerCountForTest { get { lock (_assemblers) return _assemblers.Count; } }

        // Reference identity against RWT's live set: the only thing telling a session from its same-name successor.
        public static bool IsLive(ServerClient client)
            => client != null && client.IsVerified && Network.ServerClients.ContainsKey(client);

        public static void HandleInbound(ServerClient client, KmhEnvelope env) => HandleInbound(client, env, overChat: false);

        public static void HandleInbound(ServerClient client, KmhEnvelope env, bool overChat)
        {
            if (env == null || string.IsNullOrEmpty(env.Kind)) return;
#if RWT_RT
            // Before every gate and meter: a dropped mark would undo a market delivery the next save already holds.
            if (env.Kind == KmhProtocol.Kind.RwtMarketPlacing) { Patches.KmhRwtMarket.OnPlacing(client, env); return; }
#endif

            // A fragment is judged by the message it completes, or a large control message from a held player never arrives.
            bool fragment = KmhFragments.IsFragment(env.Kind);
            if (!fragment && (Features.Enforcement.EnforcementAdmission.IsHeld(client)
                              || Features.Enforcement.EnforcementAdmission.IsRestricted(client))
                && !Features.Enforcement.EnforcementAdmission.IsControl(env.Kind)) return;

            // Enforced on arrival: a modified client ignoring the advertised policy must not run the economy over chat.
            if (!fragment && overChat && !ChatMayCarry(env.Kind))
            {
                ServerLog.Verbose($"Blocked '{env.Kind}' from {client?.GetData<UserFile>()?.Username ?? "?"} - feature traffic over RWT chat is off on this server.");
                return;
            }

            // Counted as one logical message, or a large legitimate transfer would trip the flood cap.
            if (fragment)
            {
                if (client == null) return;
                // Metered per chunk: each finished transfer costs a full hash and parse before its kind is checked.
                if (!AllowFragment(client)) return;
                KmhFragments.Assembler asm;
                lock (_assemblers)
                {
                    if (!_assemblers.TryGetValue(client, out asm))
                        _assemblers[client] = asm = new KmhFragments.Assembler();
                }
                KmhEnvelope whole = asm.Accept(env, out string why);
                if (why != null && MayLog(client, "fragment")) ServerLog.Warn($"Transport: dropped fragment from {client.GetData<UserFile>()?.Username ?? "?"} - {why}");
                if (whole != null) HandleInbound(client, whole, overChat);
                return;
            }

            // Enforced server-side, so a modified client that ignores its own version gate still cannot proceed.
            // Incompatible is admitted like HelloAck: it is how a client that never will be compatible says so.
            if (env.Kind != KmhProtocol.Kind.HelloAck && env.Kind != KmhProtocol.Kind.Ping
                && env.Kind != KmhProtocol.Kind.Incompatible
                && !KmhHandshakeHandler.IsCompatible(client))
            {
                NoteEarlyDrop(client?.GetData<UserFile>()?.Username ?? "?");
                return;
            }

            // Dropped silently, since every request rebuilds a whole snapshot and the client's next refresh recovers.
            if (CountsTowardInboundCap(env.Kind))
            {
                if (!AllowInbound(client, env.Kind)) return;
            }
            else if (!AllowHandshake(client)) return;

            bool was = _onRwtConnection;
            _onRwtConnection = overChat;
            try { Deliver(client, env); }
            finally { _onRwtConnection = was; }
        }

        // Set while a handler runs for a message that came on RWT's own connection, behind that client's earlier packets.
        [ThreadStatic] private static bool _onRwtConnection;
        internal static bool OnRwtConnection => _onRwtConnection;

        // Sent by the client on its own and re-sent until taken: a refusal is logged, never shown, as the player did nothing.
        internal static bool Unprompted(string kind) => kind == KmhProtocol.Kind.QuestSiteSync;

        // Admitted and metered on arrival already, so a deposit held through maintenance re-enters here, gates first;
        // a stop lands it past the gate, which it never opens again.
        internal static void Redeliver(ServerClient client, KmhEnvelope env, bool pastGate) => Deliver(client, env, pastGate);

        private static void Deliver(ServerClient client, KmhEnvelope env, bool pastGate = false)
        {
            // Every feature the kind depends on must be on: a federation route with guilds off has no guild to act for.
            string off = Features.FeaturesConfig.Current.FirstDisabled(Features.FeaturesConfig.FeaturesForKind(env.Kind));
            if (off != null)
            {
                ServerLog.Verbose($"Blocked '{env.Kind}' - {off} disabled by server config");
                return;
            }

            // Mutations only, reads pass: stores may not be loaded yet, or files may be rewritten under the economy.
            bool mutation = Maintenance.KmhMaintenanceGate.WouldBlock(env.Kind);
            if (mutation && !Maintenance.KmhReadiness.IsReady)
            {
                ServerLog.Verbose($"Blocked '{env.Kind}' - {Maintenance.KmhReadiness.Describe()}");
                if (!Unprompted(env.Kind)) Notify(client, "negative", Results.KmhErrorText.SafeMessage(Results.KmhErrorCode.InvalidState));
                return;
            }
            if (!pastGate && Maintenance.KmhMaintenanceGate.ShouldBlock(env.Kind))
            {
                if (Features.Treasury.TreasuryHandler.ParkIfApproved(client, env)) return;
                ServerLog.Verbose($"Blocked '{env.Kind}' - {Maintenance.KmhMaintenanceGate.Describe()}");
                if (!Unprompted(env.Kind)) Notify(client, "negative", Results.KmhErrorText.SafeMessage(Results.KmhErrorCode.InvalidState));
                return;
            }

            // A staff freeze stops this account's value moves; chat, reports and reads still pass.
            string frozen = Features.Moderation.KmhEconomyGuard.RefusalFor(client?.GetData<UserFile>()?.Username, env.Kind);
            if (frozen != null)
            {
                ServerLog.Verbose($"Blocked '{env.Kind}' from {client?.GetData<UserFile>()?.Username} - account frozen by staff");
                Notify(client, "negative", frozen);
                return;
            }

            if (!Handlers.TryGetValue(env.Kind, out Action<ServerClient, KmhEnvelope> handler))
            {
                ServerLog.Verbose($"No handler for kind '{env.Kind}' from {client?.GetData<UserFile>()?.Username ?? "?"}");
                return;
            }

            KmhInterest.Touch(client?.GetData<UserFile>()?.Username, env.Kind);

            // Counted before the second look at the gate, so a shutdown that closed it a moment ago either waits
            // for this handler or this handler sees the gate closed.
            if (mutation)
            {
                EnterMutation();
                if (!pastGate && Maintenance.KmhMaintenanceGate.ShouldBlock(env.Kind))
                {
                    LeaveMutation();
                    if (Features.Treasury.TreasuryHandler.ParkIfApproved(client, env)) return;
                    Notify(client, "negative", Results.KmhErrorText.SafeMessage(Results.KmhErrorCode.InvalidState));
                    return;
                }
            }

            ServerClient priorAsker = _asker;
            Dictionary<string, string> priorHave = _have;
            _have  = HeldCopies(env.Have);
            _asker = _have == null ? null : client;
            try
            {
                handler(client, env);
            }
            catch (Exception ex)
            {
                if (MayLog(client, "threw:" + env.Kind)) ServerLog.Error($"Handler '{env.Kind}' threw", ex);
            }
            finally
            {
                _asker = priorAsker;
                _have  = priorHave;
                if (mutation) LeaveMutation();
                // Sent here, not per handler: without it a client cannot tell a deliberate repeat from a retry.
                if (!string.IsNullOrEmpty(env.OpId))
                    SendTo(client, KmhProtocol.Kind.OpResult, new { op = env.OpId });
            }
        }

        // Mutating handlers are counted with every other ingress's value moves; barriers wait on the shared count.
        internal static int InFlightMutations => Maintenance.KmhValueOps.InFlight;

        private static void EnterMutation() => Maintenance.KmhValueOps.Enter();
        private static void LeaveMutation() => Maintenance.KmhValueOps.Leave();

        internal static bool WaitForIdle(TimeSpan max) => Maintenance.KmhValueOps.WaitForIdle(max);

        internal static IDisposable HoldMutationForTest() { EnterMutation(); return new MutationHold(); }
        private sealed class MutationHold : IDisposable { public void Dispose() => LeaveMutation(); }

        // One line per window, because a briefly-racing client can burst dozens of early packets.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Count, long WindowTicks)> _earlyDrops
            = new System.Collections.Concurrent.ConcurrentDictionary<string, (int, long)>(StringComparer.OrdinalIgnoreCase);
        private static void NoteEarlyDrop(string username)
        {
            long now = DateTime.UtcNow.Ticks;
            var e = _earlyDrops.AddOrUpdate(username, (1, now), (_, cur) => (cur.Count + 1, cur.WindowTicks));
            if (e.Count == 1 || now - e.WindowTicks > TimeSpan.FromSeconds(10).Ticks)
            {
                if (e.Count > 1) ServerLog.Verbose($"Dropped {e.Count} early Colony Nexus packet(s) from {username} before handshake completed.");
                _earlyDrops[username] = (0, now);
            }
        }

        // The handshake always rides chat (it is how a client finds the API); the fallback setting is for features only.
        internal static bool IsTransportControlKind(string kind)
            => Features.Enforcement.EnforcementAdmission.IsControl(kind)
            || kind == KmhProtocol.Kind.Hello || kind == KmhProtocol.Kind.HelloAck
            || kind == KmhProtocol.Kind.Ping  || kind == KmhProtocol.Kind.Pong
            || kind == KmhProtocol.Kind.RwtMarketPlacing;

        // A gift confirmation counts only behind its save upload, which is on RWT's connection.
        internal static bool ChatMayCarry(string kind)
            => IsTransportControlKind(kind) || kind == KmhProtocol.Kind.RwtTransferAck
            || Features.Transport.TransportConfig.Current.AllowChatTransportFallback;

        // Self-test hook, cleared in a finally: a fabricated ServerClient has no socket to answer over.
        internal static Action<ServerClient, string, object> OutboundForTest;

        public static bool SendTo(ServerClient client, string kind, object data)
        {
            if (AsksAbout(client, kind)) return SendReply(client, HashedOrPlain(kind, data), null);
            if (OutboundForTest != null) { OutboundForTest(client, kind, data); return true; }
            return SendToReal(client, kind, data);
        }

        // Set while a request that named its held copies is handled, on that handler's thread only.
        [ThreadStatic] private static ServerClient _asker;
        [ThreadStatic] private static Dictionary<string, string> _have;
        internal const int MaxHeldNamed = 4;

        internal static Dictionary<string, string> HeldCopies(Newtonsoft.Json.Linq.JToken have)
        {
            if (!(have is Newtonsoft.Json.Linq.JObject o) || !o.HasValues) return null;
            var held = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Newtonsoft.Json.Linq.JProperty p in o.Properties())
            {
                if (held.Count >= MaxHeldNamed) break;
                if (p.Value?.Type == Newtonsoft.Json.Linq.JTokenType.String) held[p.Name] = (string)p.Value;
            }
            return held.Count == 0 ? null : held;
        }

        // A held session's payload is bound to it, so only an admitted one is answered this way.
        private static bool AsksAbout(ServerClient client, string kind)
            => _have != null && client != null && ReferenceEquals(client, _asker) && kind != KmhProtocol.Kind.Unchanged
            && _have.ContainsKey(kind) && !Features.Enforcement.EnforcementAdmission.IsHeld(client);

        private static bool SendReply(ServerClient client, KmhEnvelope env, Prepared shared)
        {
            bool same = _have.TryGetValue(env.Kind, out string held) && Holds(held, env.Hash);
            ReplyForTest?.Invoke(client, env, same);
            if (same) return SendTo(client, KmhProtocol.Kind.Unchanged, UnchangedPayload(env));
            if (OutboundForTest != null) { OutboundForTest(client, env.Kind, env.Payload); return true; }
            return SendPrepared(client, env.Kind, shared ?? new Prepared(env));
        }

        // The revision this build stamped goes with it, so the replayed copy ranks as the newest reply, as a full one would.
        internal static object UnchangedPayload(KmhEnvelope env)
            => env.BoardRevision is long r ? new { kind = env.Kind, h = env.Hash, revision = r } : (object)new { kind = env.Kind, h = env.Hash };

        // A client names up to this many copies per kind, space-separated, newest first.
        internal const int MaxHashesPerKind = 8;

        internal static bool Holds(string held, string hash)
        {
            if (string.IsNullOrEmpty(held) || string.IsNullOrEmpty(hash)) return false;
            int seen = 0, at = 0;
            while (at < held.Length && seen < MaxHashesPerKind)
            {
                int end = held.IndexOf(' ', at);
                if (end < 0) end = held.Length;
                if (end > at)
                {
                    seen++;
                    if (end - at == hash.Length && string.CompareOrdinal(held, at, hash, 0, hash.Length) == 0) return true;
                }
                at = end + 1;
            }
            return false;
        }

        // Self-test hook: runs body as a handler answering asker's request that named have.
        internal static void AnsweringForTest(ServerClient asker, Newtonsoft.Json.Linq.JToken have, Action body)
        {
            ServerClient priorAsker = _asker;
            Dictionary<string, string> priorHave = _have;
            _have  = HeldCopies(have);
            _asker = _have == null ? null : asker;
            try { body(); }
            finally { _asker = priorAsker; _have = priorHave; }
        }

        // Self-test hook: each reply sent in answer to a "have", and whether it went as "unchanged".
        internal static Action<ServerClient, KmhEnvelope, bool> ReplyForTest;

        internal static List<Features.Transport.KmhApiServer.Framed> FragmentsForTest(string kind, object data, int limit, bool deflate)
            => new Prepared(new KmhEnvelope(kind, data)).PartsFor(kind, limit, deflate);

        // A held session's payload is bound to it, so only the others share one serialized copy.
        public static int SendToMany(IEnumerable<ServerClient> clients, string kind, object data)
        {
            Prepared shared = null; int sent = 0;
            foreach (ServerClient c in clients ?? Array.Empty<ServerClient>())
            {
                if (c == null) continue;
                if (OutboundForTest != null) { OutboundForTest(c, kind, data); sent++; continue; }
                if (Features.Enforcement.EnforcementAdmission.IsHeld(c)) { if (SendToReal(c, kind, data)) sent++; continue; }
                shared ??= new Prepared(Frame(kind, data));
                if (SendPrepared(c, kind, shared)) sent++;
            }
            return sent;
        }

        private static bool SendToReal(ServerClient client, string kind, object data)
            => SendPrepared(client, kind, new Prepared(Features.Enforcement.EnforcementAdmission.IsHeld(client)
                ? new KmhEnvelope(kind, Features.Enforcement.EnforcementAdmission.Bind(client, data))
                : Frame(kind, data)));

        // The kinds a client asks for again: "x.request" is answered by "x" or "x.snapshot", the rule the client derives too.
        private static readonly HashSet<string> Boards = BoardKinds();

        private static HashSet<string> BoardKinds()
        {
            var all = new HashSet<string>(StringComparer.Ordinal);
            foreach (System.Reflection.FieldInfo f in typeof(KmhProtocol.Kind).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                if (f.IsLiteral && f.GetRawConstantValue() is string v) all.Add(v);
            var boards = new HashSet<string>(StringComparer.Ordinal);
            foreach (string k in all)
            {
                if (!k.EndsWith(".request", StringComparison.Ordinal)) continue;
                string stem = k.Substring(0, k.Length - ".request".Length);
                if (all.Contains(stem)) boards.Add(stem);
                else if (all.Contains(stem + ".snapshot")) boards.Add(stem + ".snapshot");
            }
            return boards;
        }

        internal static bool IsBoard(string kind) => kind != null && Boards.Contains(kind);

        // A board names its content wherever it goes, so the client can quote whichever copy it last received. One that cannot
        // be serialized here goes out unhashed, so it fails inside its own send's try as in v1.3.1.1, never out into a broadcast loop.
        private static KmhEnvelope Frame(string kind, object data)
            => IsBoard(kind) ? HashedOrPlain(kind, data) : new KmhEnvelope(kind, data);

        // A reply to a client naming its copies, or one shared reply, fails as a broadcast does: inside its send, never out of it.
        private static KmhEnvelope HashedOrPlain(string kind, object data)
        {
            try { return KmhEnvelope.Hashed(kind, data); }
            catch (System.Exception ex)
            {
                ServerLog.Warn($"Router: '{kind}' could not be serialized for its hash ({ex.GetType().Name}: {ex.Message}) - sending it unhashed.");
                return new KmhEnvelope(kind, data);
            }
        }

        internal static KmhEnvelope FrameForTest(string kind, object data) => Frame(kind, data);

        // One payload bound for many clients: serializing, encoding and framing happen here once, not once per client.
        private sealed class Prepared
        {
            internal Prepared(KmhEnvelope env) { Env = env; }
            internal readonly KmhEnvelope Env;
            internal string Wire;                                  // only a chat fallback or a fragment cut needs the string
            internal int    SplitLimit;                            // the frame budget Parts were cut to; 0 = nothing cut yet
            internal List<Features.Transport.KmhApiServer.Framed> Parts;

            // Two encodings, since one broadcast can face peers with and without deflate; each is built at most once.
            private Features.Transport.KmhApiServer.Framed _raw, _deflated;
            private bool _rawTried, _deflatedTried;

            // Locked because a SharedReply's frame is reached from several connections' threads at once.
            internal string WireOnce() { lock (this) return Wire ?? (Wire = Env.Serialize()); }

            internal Features.Transport.KmhApiServer.Framed FrameFor(bool deflate)
            {
                lock (this)
                {
                    if (deflate)
                    {
                        if (!_deflatedTried) { _deflatedTried = true; _deflated = Features.Transport.KmhApiServer.Encode(Env, true); }
                        return _deflated;
                    }
                    if (!_rawTried) { _rawTried = true; _raw = Features.Transport.KmhApiServer.Encode(Env, false); }
                    return _raw;
                }
            }

            // Peers negotiate the same budget in practice, so the cut is reused; a different one re-cuts and replaces it.
            private List<Features.Transport.KmhApiServer.Framed> _deflatedParts;
            private int _deflatedLimit;

            internal List<Features.Transport.KmhApiServer.Framed> PartsFor(string kind, int limit, bool deflate = false)
            {
                lock (this) return PartsLocked(kind, limit, deflate);
            }

            private List<Features.Transport.KmhApiServer.Framed> PartsLocked(string kind, int limit, bool deflate)
            {
                if (deflate)
                {
                    if (_deflatedParts != null && _deflatedLimit == limit) return _deflatedParts;
                    List<KmhEnvelope> dcut = KmhFragments.Split(kind, WireOnce(), limit);
                    if (dcut == null) return null;
                    _deflatedParts = Features.Transport.KmhApiServer.EncodeAll(dcut, true);
                    _deflatedLimit = _deflatedParts == null ? 0 : limit;
                    return _deflatedParts;
                }
                if (Parts != null && SplitLimit == limit) return Parts;
                List<KmhEnvelope> cut = KmhFragments.Split(kind, WireOnce(), limit);
                if (cut == null) return null;
                Parts      = Features.Transport.KmhApiServer.EncodeAll(cut);
                SplitLimit = Parts == null ? 0 : limit;
                return Parts;
            }
        }

        // One reply many connections are answered with over a few seconds: encoded once, otherwise sent as SendTo would.
        internal sealed class SharedReply
        {
            internal SharedReply(string kind, object data) { Kind = kind; Data = data; }
            internal readonly string Kind;
            internal readonly object Data;
            private Prepared _frame;

            internal bool SendTo(ServerClient client)
            {
                if (client == null) return false;
                if (Features.Enforcement.EnforcementAdmission.IsHeld(client)) return KmhRouter.SendTo(client, Kind, Data);
                Prepared p;
                lock (this) p = _frame ??= new Prepared(HashedOrPlain(Kind, Data));
                if (AsksAbout(client, Kind)) return SendReply(client, p.Env, p);
                if (OutboundForTest != null) { OutboundForTest(client, Kind, Data); return true; }
                return SendPrepared(client, Kind, p);
            }

            internal string HashForTest { get { lock (this) return (_frame ??= new Prepared(KmhEnvelope.Hashed(Kind, Data))).Env.Hash; } }
        }

        private static bool SendPrepared(ServerClient client, string kind, Prepared prep)
        {
            if (Features.Enforcement.EnforcementAdmission.IsHeld(client)
                && !Features.Enforcement.EnforcementAdmission.IsControl(kind)) return false;
            if (client?.Listener == null)
            {
                ServerLog.Verbose($"SendTo '{kind}' dropped - no active listener");
                return false;
            }

            try
            {
                string user = client.GetData<UserFile>()?.Username;

                // Connection first, THEN encode: a peer on the chat fallback must not pay to build API bytes.
                SR api = SR.NotConnected;
                if (Features.Transport.KmhApiServer.IsConnected(client))
                {
                    Features.Transport.KmhApiServer.Framed framed =
                        prep.FrameFor(Features.Transport.KmhApiServer.PeerSupportsDeflate(client));
                    api = framed == null ? SR.SerializationFailure
                                         : Features.Transport.KmhApiServer.Send(client, framed);
                }
                if (api == SR.Sent) return true;

                if (api == SR.TooLarge)
                {
                    if (!Features.Transport.KmhApiServer.PeerSupportsFragments(client))
                    {
                        ServerLog.Warn($"Transport: '{kind}' is too large for {user}, whose client cannot reassemble fragments - update the client.");
                        return false;
                    }
                    var parts = prep.PartsFor(kind, Features.Transport.KmhApiServer.SafeFrameBytesFor(client),
                                              Features.Transport.KmhApiServer.PeerSupportsDeflate(client));
                    if (parts == null) return false;
                    api = Features.Transport.KmhApiServer.SendFragments(client, parts);
                    if (api == SR.Sent)
                    {
                        ServerLog.Verbose($"Transport: '{kind}' to {user} sent as {parts.Count} fragment(s), {prep.Wire.Length} logical bytes.");
                        return true;
                    }
                }

                // A write that threw may still have reached the peer, so nothing is retried: snapshots return on refresh,
                // and owed value is recovered by its own record.
                if (api != SR.NotConnected)
                {
                    ServerLog.Verbose($"Transport: '{kind}' to {user} failed mid-write ({api}) - not resent over chat, since the peer may already have it.");
                    return false;
                }

                if (!ChatMayCarry(kind))
                {
                    ServerLog.Verbose($"Transport: '{kind}' to {user} dropped - the API link is down and this server does not allow feature traffic over RWT chat.");
                    return false;
                }

                string wire = prep.WireOnce();
                // The chat fallback carries the same ceiling, so an oversized envelope must not go there either.
                if (wire.Length > MaxEnvelopeBytes)
                {
                    List<KmhEnvelope> chatParts = KmhFragments.Split(kind, wire, MaxEnvelopeBytes);
                    if (chatParts == null) return false;
                    foreach (KmhEnvelope part in chatParts)
                    {
                        client.Listener.EnqueuePacket(RwtCompat.ChatHeader, new PKT_Chat
                        { Username = KmhProtocol.SystemUsername, Message = part.Serialize(), IsCommand = false });
                    }
                    ServerLog.Verbose($"Transport: '{kind}' to {user} sent as {chatParts.Count} chat fragment(s).");
                    return true;
                }
                PKT_Chat pkt = new PKT_Chat
                {
                    Username  = KmhProtocol.SystemUsername,
                    Message   = wire,
                    IsCommand = false,
                };

                // A client dropping mid-send must fail this call, not throw out into a broadcast loop.
                client.Listener.EnqueuePacket(RwtCompat.ChatHeader, pkt);
                return true;
            }
            catch (Exception ex)
            {
                ServerLog.Warn($"SendTo '{kind}' failed: {ex.Message}");
                return false;
            }
        }

        // For state the player sees without opening a KMH window, where interest gating leaves the map stale.
        // Players handed the same object share one encode; a held session's payload is bound to it alone, as SendToMany does.
        public static void BroadcastToVerified(string kind, Func<string, object> buildFor)
        {
            if (buildFor == null) return;
            var prepared = new Dictionary<object, Prepared>(ReferenceEqualityComparer.Instance);
            foreach (ServerClient c in Network.ServerClients.Keys)
            {
                if (c?.IsVerified != true) continue;
                string u = c.GetData<UserFile>()?.Username;
                if (string.IsNullOrEmpty(u)) continue;
                object data = buildFor(u);
                if (data == null || OutboundForTest != null || Features.Enforcement.EnforcementAdmission.IsHeld(c)) { SendTo(c, kind, data); continue; }
                if (!prepared.TryGetValue(data, out Prepared p)) prepared[data] = p = new Prepared(Frame(kind, data));
                SendPrepared(c, kind, p);
            }
        }

        // Only clients with the feature open, so a mutation costs no packets for everyone else.
        public static void BroadcastToInterested(string kind, Func<string, object> buildFor)
        {
            BroadcastToInterested(kind, null, buildFor);
        }

        // A shared key promises identical bytes, so one build per key; null falls back to reference equality.
        public static void BroadcastToInterested(string kind, Func<string, string> shareKey, Func<string, object> buildFor)
        {
            if (buildFor == null) return;

            // Clients arrive in hash order, so a guild's members are rarely adjacent: builds are kept per key for the loop.
            var byKey = new Dictionary<string, Prepared>(StringComparer.Ordinal);
            var byData = new Dictionary<object, Prepared>(ReferenceEqualityComparer.Instance);
            Prepared forNull = null;

            foreach (ServerClient c in Network.ServerClients.Keys)
            {
                if (c?.IsVerified != true) continue;
                string u = c.GetData<UserFile>()?.Username;
                if (string.IsNullOrEmpty(u) || !KmhInterest.IsInterested(u, kind)) continue;

                string key = shareKey?.Invoke(u);
                if (key == null || !byKey.TryGetValue(key, out Prepared p))
                {
                    object data = buildFor(u);
                    if (data == null) p = forNull ??= new Prepared(Frame(kind, null));
                    else if (!byData.TryGetValue(data, out p)) byData[data] = p = new Prepared(Frame(kind, data));
                    if (key != null) byKey[key] = p;
                }
                SendPrepared(c, kind, p);
            }
        }

        // level is positive, negative or neutral.
        public static void Notify(ServerClient client, string level, string text)
            => SendTo(client, KmhProtocol.Kind.Notice, new { level, text });

        // False when offline, which is ordinary: they catch up on the client's next refresh.
        public static bool SendToUsername(string username, string kind, object data)
        {
            ServerClient c = ResolveClient(username);
            return c != null && SendTo(c, kind, data);
        }

        // On the chat fallback the API outbox stays empty, so paced senders also count what waits in RWT's own queue.
        internal static long QueuedBytesFor(ServerClient client)
        {
            long total = Features.Transport.KmhApiServer.QueuedBytesFor(client);
            try
            {
                object listener = client?.Listener;
                if (listener == null || !(_packetQueue?.GetValue(listener) is System.Collections.IEnumerable queue)) return total;
                foreach (object item in queue)
                {
                    object pkt = item?.GetType().GetProperty("Value")?.GetValue(item);
                    total += pkt is PKT_Chat chat ? (chat.Message?.Length ?? 0) : 256;
                }
            }
            catch (Exception) { }
            return total;
        }
        private static readonly System.Reflection.PropertyInfo _packetQueue = HarmonyLib.AccessTools.Property(typeof(Listener), "PacketQueue");

        public static ServerClient ResolveClient(string username) => Newest(Network.ServerClients.Keys, username);

        // A replaced or closing session drops what is queued to it, so deliveries go to the newest live one.
        internal static ServerClient Newest(IEnumerable<ServerClient> clients, string username)
        {
            if (string.IsNullOrEmpty(username)) return null;
            ServerClient best = null;
            foreach (ServerClient c in clients)
            {
                if (c?.IsVerified != true || Patches.Patch_ServerNetwork_SkipUnloggedPeers.Leaving(c)) continue;
                if (!string.Equals(c.GetData<UserFile>()?.Username, username, System.StringComparison.OrdinalIgnoreCase)) continue;
                if (best == null || Patches.Patch_ServerNetwork_SkipUnloggedPeers.SessionId(c) > Patches.Patch_ServerNetwork_SkipUnloggedPeers.SessionId(best)) best = c;
            }
            return best;
        }
    }
}
