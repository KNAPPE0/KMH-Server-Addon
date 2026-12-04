using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Features.Global;
using KMHServerAddon.SubProtocol;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Features.LinkedAccounts
{
    // The one answer to "Discord user D acts as player P". Global proves who someone is; it never grants anything.
    internal static class DiscordIdentity
    {
        public const string Display = "display", Act = "act", Economy = "economy";
        public const string Unlinked = "unlinked", Unconfirmed = "unconfirmed", Ambiguous = "ambiguous", Rejoin = "rejoin", Suspended = "suspended";

        // The account proof comes only from a ticket; the Discord proof only from a lookup. Neither renews the other.
        internal const long AccountFreshSeconds = 7 * 24 * 3600;
        internal const long ActCheckSeconds     = 24 * 3600;
        internal const long EconomyCheckSeconds = 3600;
        // A lookup that failed is not asked again for this long, so a burst of Discord commands cannot flood Global.
        internal const long FailedLookupSeconds = 60;

        internal static Func<long> NowForTest;
        private static long Now => NowForTest?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        internal static bool LegacyAllowed => Discord.DiscordBridge.Config?.LegacyCodeLinking ?? true;

        // A bot configured and enabled, here or through the coordinator; without one a Discord link has no use on this server.
        internal static bool ServerUsesDiscord => Discord.DiscordBridge.Config?.IsEnabled == true;

        internal static long CheckWindow(string purpose)
            => purpose == Economy ? EconomyCheckSeconds : purpose == Act ? ActCheckSeconds : long.MaxValue;

        public static string PlayerFor(ulong discordId, string purpose) => PlayerFor(discordId, purpose, out _);

        // Reads only stored evidence; callers that may need a re-check await ConfirmAsync first, so a skipped one fails closed.
        public static string PlayerFor(ulong discordId, string purpose, out string why)
        {
            why = Unlinked;
            if (discordId == 0) return null;
            long now = Now;
            long window = CheckWindow(purpose);

            string verified = null;
            string blocked = null;
            foreach (KeyValuePair<string, GlobalDiscordLink> kv in LinkedAccountsStore.GlobalLinksNaming(discordId))
            {
                GlobalDiscordLink g = kv.Value;
                if (!g.IsAccepted) continue;
                if (g.IsSuspended) { blocked = Suspended; continue; }
                if (now - g.AccountVerifiedAtUnix > AccountFreshSeconds) { blocked ??= Rejoin; continue; }
                if (window != long.MaxValue && now - g.DiscordCheckedAtUnix > window) { blocked = Unconfirmed; continue; }
                if (verified != null && !string.Equals(verified, kv.Key, StringComparison.OrdinalIgnoreCase))
                {
                    ServerLog.Error($"Discord link: Discord id {discordId} is the verified link of both '{verified}' and '{kv.Key}' - refusing to act as either.");
                    why = Ambiguous;
                    return null;
                }
                verified = kv.Key;
            }
            if (verified != null) { why = ""; return verified; }
            // An account Global cannot vouch for right now is not swapped for whichever other account a legacy link names.
            if (blocked != null) { why = blocked; return null; }

            if (!LegacyAllowed) return null;
            string legacy = LinkedAccountsStore.FindUsernameByDiscordId(discordId);
            if (legacy == null) return null;
            // Once an account accepted a verified link, its legacy link is governed by it and never acts on its own.
            GlobalDiscordLink own = LinkedAccountsStore.GlobalLinkFor(legacy);
            if (own != null && own.IsAccepted) return null;
            why = "";
            return legacy;
        }

        // A ban follows the Discord account: any account naming it, paused or governed links included, so pausing or
        // revoking a link cannot bring a banned player's Discord back (A4).
        public static bool AnyLinkedAccountBanned(ulong discordId)
        {
            foreach (string account in LinkedAccountsStore.AccountsNaming(discordId))
                if (Moderation.BanGate.IsBannedAccount(account)) return true;
            return false;
        }

        // The Discord account this player acts as for a purpose, by the same rules read the other way round.
        public static ulong DiscordFor(string username, string purpose)
        {
            if (string.IsNullOrEmpty(username)) return 0;
            GlobalDiscordLink g = LinkedAccountsStore.GlobalLinkFor(username);
            ulong candidate = g != null && g.IsAccepted ? g.Snowflake : LinkedAccountsStore.DiscordIdFor(username);
            return candidate != 0 && string.Equals(PlayerFor(candidate, purpose), username, StringComparison.OrdinalIgnoreCase) ? candidate : 0;
        }

        public static Task ConfirmForEconomyAsync(ulong discordId, CancellationToken ct = default) => ConfirmAsync(discordId, Economy, ct);

        // The only place Discord evidence is renewed; one lookup per Global player, and failures back off.
        public static async Task ConfirmAsync(ulong discordId, string purpose, CancellationToken ct = default)
        {
            if (discordId == 0) return;
            long window = CheckWindow(purpose);
            if (window == long.MaxValue) return;
            long now = Now;
            var answers = new Dictionary<string, LookupAnswer>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, GlobalDiscordLink> kv in LinkedAccountsStore.GlobalLinksNaming(discordId))
            {
                GlobalDiscordLink g = kv.Value;
                if (!g.IsAccepted || g.IsSuspended || g.GlobalId.Length == 0 || now - g.AccountVerifiedAtUnix > AccountFreshSeconds
                    || now - g.DiscordCheckedAtUnix <= window) continue;
                if (!answers.TryGetValue(g.GlobalId, out LookupAnswer a))
                {
                    if (RecentlyFailed(g.GlobalId, now)) continue;
                    a = await AskAsync(g.GlobalId, ct).ConfigureAwait(false);
                    answers[g.GlobalId] = a;
                }
                ApplyLookup(kv.Key, g, a, Now);
            }
        }

        internal sealed class LookupAnswer
        {
            public bool   Answered;
            public bool   Linked;
            // Global's "this player has not approved this server": as final an answer as "not linked".
            public bool   NotApproved;
            public ulong  DiscordId;
            public string Username = "";
            public string Why = "";
            public static LookupAnswer Failed(string why) => new LookupAnswer { Answered = false, Why = why ?? "" };
        }

        internal static Func<string, CancellationToken, Task<LookupAnswer>> LookupForTest;

        private static readonly object _failLock = new object();
        private static readonly Dictionary<string, long> _failedAt = new Dictionary<string, long>(StringComparer.Ordinal);

        private static bool RecentlyFailed(string globalId, long now)
        {
            lock (_failLock) return _failedAt.TryGetValue(globalId, out long at) && now - at <= FailedLookupSeconds;
        }

        private static async Task<LookupAnswer> AskAsync(string globalId, CancellationToken ct)
        {
            LookupAnswer a;
            try { a = await (LookupForTest ?? LookupAsync)(globalId, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { a = LookupAnswer.Failed(ex.GetType().Name); }
            lock (_failLock)
            {
                if (a == null || !a.Answered)
                {
                    _failedAt[globalId] = Now;
                    if (_failedAt.Count > 4096) _failedAt.Clear();
                }
                else _failedAt.Remove(globalId);
            }
            return a ?? LookupAnswer.Failed("no answer");
        }

        // Same player, same Discord: only the Discord proof moves. Any other answer pauses the link and keeps every record;
        // only that player's own ticket without Discord removes anything.
        private static void ApplyLookup(string username, GlobalDiscordLink g, LookupAnswer a, long now)
        {
            if (a == null || !a.Answered) return;
            if (a.Linked && !a.NotApproved && a.DiscordId == g.Snowflake)
            {
                if (!LinkedAccountsStore.MarkDiscordChecked(username, g.GlobalId, g.Snowflake, now, ShowName(a.Username)))
                    ServerLog.Verbose($"Discord link: could not record that Global re-confirmed '{username}'.");
                return;
            }
            string why = a.NotApproved ? "the player no longer approves this server on Colony Nexus Global"
                       : a.Linked ? "Colony Nexus Global now links that player to another Discord account"
                       : "Colony Nexus Global says that player unlinked Discord";
            if (LinkedAccountsStore.SuspendGlobalLink(username, g.GlobalId, g.Snowflake, now)) Audit(username, "paused", g, why);
        }

        // Only a v2 ticket from the stored link's own Global player revokes it; a legacy link to its Discord goes with it.
        private static void Revoke(string username, string globalId, string why)
        {
            GlobalDiscordLink had = LinkedAccountsStore.GlobalLinkFor(username);
            if (had == null || !LinkedAccountsStore.ClearGlobalLink(username, globalId, out bool legacyDropped)) return;
            Audit(username, "cleared", had, why);
            if (had.IsAccepted && !legacyDropped)
                Extensibility.KmhEventBus.Instance.RaisePlayerUnlinked(new KMH.Sdk.Server.Events.PlayerUnlinkedEvent { Username = username, PreviousDiscordDisplay = had.DiscordUsername, DiscordId = had.Snowflake });
            if (!legacyDropped) return;
            ServerLog.Info($"Discord link: '{username}' legacy link dropped with the Global unlink (Discord {had.DiscordId}).");
            LinkedAccountsHandler.BroadcastSnapshot();
        }

        // Signed by this server's key; Global answers only for a player who approved this server.
        private static async Task<LookupAnswer> LookupAsync(string globalId, CancellationToken ct)
        {
            GlobalConfig cfg = GlobalConfig.Current;
            if (cfg == null || string.IsNullOrEmpty(KmhServerIdentity.Id)) return LookupAnswer.Failed("no Global identity");
            DiscordLookupBody body = new DiscordLookupBody
            {
                ServerId       = KmhServerIdentity.Id,
                IssuedAtUnix   = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Nonce          = Guid.NewGuid().ToString("N"),
                Generation     = cfg.SigningGeneration,
                PlayerGlobalId = globalId,
            };
            body.Signature = KmhServerKey.Sign(body.Canonical());
            if (string.IsNullOrEmpty(body.Signature)) return LookupAnswer.Failed("no signing key");

            GlobalCallResult r = await new KmhGlobalClient(cfg.BaseUrl).PostAsync(DiscordLookupBody.Path, body, null, ct).ConfigureAwait(false);
            if (IsNotApproved(r)) return new LookupAnswer { Answered = true, NotApproved = true };
            if (!r.Ok || r.Body == null)
            {
                ServerLog.Verbose($"Discord link: Global could not confirm a link ({(r.Unreachable ? "unreachable" : r.ErrorCode)}).");
                return LookupAnswer.Failed(r.Unreachable ? "unreachable" : r.ErrorCode);
            }
            return ReadAnswer(r.Body, globalId);
        }

        // Global's own refusal for this endpoint, never a proxy's bare 404 or a route an older Global lacks.
        internal static bool IsNotApproved(GlobalCallResult r)
            => r != null && !r.Ok && r.Status == 404 && (r.ErrorCode ?? "").StartsWith("KMH-DSC-", StringComparison.Ordinal);

        // An answer about some other player is no answer, so a misrouted reply can never confirm anyone.
        internal static LookupAnswer ReadAnswer(JObject body, string askedFor)
        {
            if (body == null || !(body["player_global_id"] is JValue p) || p.Type != JTokenType.String
                || !string.Equals((string)p, askedFor, StringComparison.Ordinal))
                return LookupAnswer.Failed("answer named another player");
            bool linked = body["linked"] is JValue l && l.Type == JTokenType.Boolean && (bool)l;
            ulong id = 0;
            if (linked && !(body["discord_id"] is JValue d && d.Type == JTokenType.String
                            && ulong.TryParse((string)d, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0))
                return LookupAnswer.Failed("linked without a Discord id");
            string name = body["discord_username"] is JValue u && u.Type == JTokenType.String ? (string)u : "";
            return new LookupAnswer { Answered = true, Linked = linked, DiscordId = linked ? id : 0, Username = linked ? name : "" };
        }

        internal static void ResetForTest()
        {
            lock (_failLock) _failedAt.Clear();
            lock (_offerLock) { _offers.Clear(); _linkedSessions.Clear(); }
            NowForTest = null;
            LookupForTest = null;
        }

        // ---- verified tickets, offers and consent ----

        private sealed class Offer { public string Username = "", GlobalId = ""; public long AccountVerifiedAt; }
        private static readonly object _offerLock = new object();
        private static readonly Dictionary<ServerClient, Offer> _offers = new Dictionary<ServerClient, Offer>();
        // The Global player whose latest v2 ticket in this session said a Discord is linked, and when.
        private static readonly Dictionary<ServerClient, (string GlobalId, long At)> _linkedSessions
            = new Dictionary<ServerClient, (string, long)>();

        public static void Forget(ServerClient client)
        {
            if (client == null) return;
            lock (_offerLock) { _offers.Remove(client); _linkedSessions.Remove(client); }
        }

        // Only a verified v2 ticket arrives here; a v1 ticket says nothing about Discord, so it changes nothing.
        internal static void OnVerifiedTicket(ServerClient client, string username, KmhJoinTicket t, long now)
        {
            if (client == null || string.IsNullOrEmpty(username) || t == null || t.Version != KmhJoinTicket.Version2) return;
            GlobalDiscordLink had = LinkedAccountsStore.GlobalLinkFor(username);
            if (!t.DiscordLinked)
            {
                Forget(client);
                if (had != null) Revoke(username, t.PlayerGlobalId, "the verified Colony Nexus account no longer has Discord");
                return;
            }
            lock (_offerLock) _linkedSessions[client] = (t.PlayerGlobalId, now);
            bool own = had != null && had.GlobalId == t.PlayerGlobalId;
            if (own && had.IsAccepted)
            {
                LinkedAccountsStore.MarkAccountVerified(username, t.PlayerGlobalId, now);
                // A paused link is asked about again, so the player can approve this server at Global once more.
                if (had.IsSuspended && ServerUsesDiscord) { SendOffer(client, username, t.PlayerGlobalId, now); return; }
                Forget(client, offersOnly: true);
                return;
            }
            if (own && had.Consent == GlobalDiscordLink.Declined) return;
            // A server without Discord asks nothing and records nothing; it asks on the first join after Discord is turned on.
            if (!ServerUsesDiscord) return;
            SendOffer(client, username, t.PlayerGlobalId, now);
        }

        private static void Forget(ServerClient client, bool offersOnly)
        {
            if (!offersOnly) { Forget(client); return; }
            lock (_offerLock) _offers.Remove(client);
        }

        // Re-asks for a Discord this session's ticket said is linked; the answer still comes through the same consent.
        public static bool Reoffer(ServerClient client, string username, out string reply)
        {
            if (!ServerUsesDiscord)
            {
                reply = "This server has no Discord bot turned on, so it does not use Discord links.";
                return false;
            }
            (string GlobalId, long At) session;
            bool linked;
            lock (_offerLock) linked = _linkedSessions.TryGetValue(client, out session);
            if (!linked || KmhVerifiedPlayers.IdFor(client) != session.GlobalId)
            {
                reply = "This session has no verified Colony Nexus Discord link to use. Link Discord on the Account page, then rejoin.";
                return false;
            }
            GlobalDiscordLink g = LinkedAccountsStore.GlobalLinkFor(username);
            if (g != null && g.IsAccepted && !g.IsSuspended && g.GlobalId == session.GlobalId)
            {
                reply = $"This server already uses Discord {Shown(g.DiscordUsername, g.Snowflake)} for your account.";
                return false;
            }
            SendOffer(client, username, session.GlobalId, session.At);
            reply = "Asked in game: use your Colony Nexus Discord link on this server?";
            return true;
        }

        // Carries no Discord id: this server learns it only from Global, after the player approved this server there.
        private static void SendOffer(ServerClient client, string username, string globalId, long verifiedAt)
        {
            lock (_offerLock) _offers[client] = new Offer { Username = username, GlobalId = globalId, AccountVerifiedAt = verifiedAt };
            KmhRouter.SendTo(client, KmhProtocol.Kind.DiscordGlobalOffer, new { });
        }

        public static void OnConsent(ServerClient client, KmhEnvelope env)
        {
            string username = client?.GetData<UserFile>()?.Username;
            bool accept = env?.GetBool("accept") ?? false;
            // Global answers over the network, so the consent finishes off the request path and replies when it is done.
            Task.Run(async () =>
            {
                try { await AnswerConsentAsync(client, username, accept).ConfigureAwait(false); }
                catch (Exception ex) { ServerLog.Verbose($"Discord link: consent threw ({ex.GetType().Name})."); }
            });
        }

        internal static async Task AnswerConsentAsync(ServerClient client, string username, bool accept)
        {
            (bool ok, string reply) = await ConsentAsync(client, username, accept).ConfigureAwait(false);
            // A refused accept makes the client withdraw the approval it just gave this server at Global.
            KmhRouter.SendTo(client, KmhProtocol.Kind.DiscordGlobalConsentResult, new { accept, ok });
            KmhRouter.Notify(client, ok ? "positive" : "negative", reply);
        }

        // Taken only from the session that was offered, while it is still verified as that player; the id is Global's answer.
        internal static async Task<(bool Ok, string Reply)> ConsentAsync(ServerClient client, string username, bool accept)
        {
            Offer o = null;
            if (client != null) lock (_offerLock) if (_offers.TryGetValue(client, out o)) _offers.Remove(client);
            if (o == null || string.IsNullOrEmpty(username) || !string.Equals(o.Username, username, StringComparison.Ordinal))
                return (false, "That Discord request is no longer open on this server. Nothing was changed.");
            if (KmhVerifiedPlayers.IdFor(client) != o.GlobalId)
                return (false, "This session is no longer verified by Colony Nexus Global, so nothing was changed. Rejoin and answer again.");

            GlobalDiscordLink had = LinkedAccountsStore.GlobalLinkFor(username);
            if (!accept)
            {
                // A decline never overwrites an accepted link, which would free a legacy link it governs.
                if (had == null || !had.IsAccepted)
                    LinkedAccountsStore.SetGlobalLink(username, new GlobalDiscordLink { GlobalId = o.GlobalId, Consent = GlobalDiscordLink.Declined });
                ServerLog.Info($"Discord link: '{username}' declined using their Colony Nexus Discord link here.");
                return (true, "Your Discord link is not used on this server. Change your mind with /kmh link use.");
            }

            LookupAnswer a = await AskAsync(o.GlobalId, CancellationToken.None).ConfigureAwait(false);
            // The session may have ended or changed hands while Global answered.
            if (KmhVerifiedPlayers.IdFor(client) != o.GlobalId || client.GetData<UserFile>()?.Username != username)
                return (false, "This session changed before Colony Nexus Global answered. Nothing was changed.");
            if (!a.Answered)
                return (false, "Colony Nexus Global could not be reached, so nothing was changed. Try again with /kmh link use.");
            if (a.NotApproved)
                return (false, "Colony Nexus Global has no approval from you for this server, so nothing was changed. Choose Use again.");
            if (!a.Linked)
                return (false, "Your Colony Nexus account has no Discord linked, so nothing was changed.");

            var link = new GlobalDiscordLink
            {
                GlobalId = o.GlobalId, DiscordId = a.DiscordId.ToString(CultureInfo.InvariantCulture), DiscordUsername = ShowName(a.Username),
                AccountVerifiedAtUnix = o.AccountVerifiedAt, DiscordCheckedAtUnix = Now, Consent = GlobalDiscordLink.Accepted,
            };
            ulong legacy = LinkedAccountsStore.DiscordIdFor(username);
            if (!LinkedAccountsStore.AcceptGlobalLink(username, link, out bool legacyDropped, out string heldBy, out bool heldViaGlobal,
                                                      out List<string> superseded))
            {
                if (heldBy == null) return (false, "The server could not record that - nothing was changed. Try again shortly.");
                string side = heldViaGlobal ? "its Colony Nexus Global link" : "a link code";
                ServerLog.Warn($"Discord link: '{username}' could not use Discord {Shown(link.DiscordUsername, link.Snowflake)} - '{heldBy}' holds it through {side}.");
                return (false, $"That Discord account is already used by the account '{heldBy}' on this server through {side}. Join as '{heldBy}' and run "
                             + $"/kmh unlink there first, or ask a server admin to run 'kmh unlink-player {heldBy}'.");
            }
            foreach (string stale in superseded)
                ServerLog.Info($"Discord link: '{stale}' paused - Colony Nexus Global now confirms Discord {Shown(link.DiscordUsername, link.Snowflake)} "
                             + $"for another Colony Nexus player, who accepted it here as '{username}'.");
            Audit(username, legacy == a.DiscordId ? "adopted" : "accepted", link, "answered in game after approving this server on Colony Nexus Global");
            Extensibility.KmhEventBus.Instance.RaisePlayerLinked(new KMH.Sdk.Server.Events.PlayerLinkedEvent { Username = username, DiscordDisplay = link.DiscordUsername, DiscordId = link.Snowflake });
            if (legacyDropped)
            {
                ServerLog.Info($"Discord link: '{username}' legacy link to Discord {legacy} dropped - the verified link names another Discord account.");
                LinkedAccountsHandler.BroadcastSnapshot();
            }
            return (true, $"This server now knows you as Discord {Shown(link.DiscordUsername, link.Snowflake)}. Undo any time with /kmh unlink.");
        }

        // Kept as received, old-style name#1234 included; anything not printable is dropped so it reads as unknown.
        internal static string ShowName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.Length > 64) return "";
            foreach (char c in raw)
            {
                UnicodeCategory cat = char.GetUnicodeCategory(c);
                if (char.IsControl(c) || cat == UnicodeCategory.Format || cat == UnicodeCategory.PrivateUse
                    || cat == UnicodeCategory.OtherNotAssigned || cat == UnicodeCategory.LineSeparator
                    || cat == UnicodeCategory.ParagraphSeparator) return "";
            }
            return raw.Trim().Replace('<', '‹').Replace('>', '›');
        }

        // Never the display name alone: an unreadable username shows as unknown, with the id that tells accounts apart.
        internal static string Shown(string username, ulong discordId)
        {
            string name = ShowName(username);
            if (name.Length == 0) return $"(unknown username, id {discordId})";
            return (name.IndexOf('#') >= 0 ? name : "@" + name) + $" (id {discordId})";
        }

        // The code prompt also shows an old-style tag, and flags a name that is not plain ASCII, where look-alike letters hide.
        internal static string ShownForCode(string username, string discriminator, ulong discordId)
        {
            string name = ShowName(username);
            if (name.Length == 0) return Shown(username, discordId);
            string tag = discriminator ?? "";
            if (tag.Length > 0 && tag.Length <= 4 && tag.Trim('0').Length > 0 && IsDigits(tag) && name.IndexOf('#') < 0) name += "#" + tag;
            string shown = Shown(name, discordId);
            foreach (char c in name) if (c < '!' || c > '~') return shown + " - not plain ASCII, so check it letter by letter";
            return shown;
        }

        private static bool IsDigits(string s)
        {
            foreach (char c in s) if (c < '0' || c > '9') return false;
            return true;
        }

        private static void Audit(string username, string what, GlobalDiscordLink g, string why)
            => ServerLog.Info($"Discord link: '{username}' {what} Discord {Shown(g.DiscordUsername, g.Snowflake)} - {why}.");

        // ---- reporting ----

        public const string StateLegacy = "legacy", StateAdopted = "adopted", StateConfirmed = "confirmed",
                            StatePending = "pending", StateDeclined = "declined", StateConflict = "conflict", StateSuspended = "suspended";

        internal static string StateOf(string username)
        {
            ulong legacy = LinkedAccountsStore.DiscordIdFor(username);
            bool legacyLinked = LinkedAccountsStore.IsLinked(username);
            GlobalDiscordLink g = LinkedAccountsStore.GlobalLinkFor(username);
            bool asked;
            lock (_offerLock)
            {
                asked = false;
                foreach (Offer o in _offers.Values) if (string.Equals(o.Username, username, StringComparison.OrdinalIgnoreCase)) asked = true;
            }
            if (g != null && g.IsAccepted)
                return g.IsSuspended ? StateSuspended
                     : legacyLinked && legacy != g.Snowflake ? StateConflict : legacyLinked ? StateAdopted : StateConfirmed;
            if (asked) return StatePending;
            if (g != null && g.Consent == GlobalDiscordLink.Declined) return StateDeclined;
            return legacyLinked ? StateLegacy : "";
        }

        internal static SortedDictionary<string, string> States()
        {
            var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string u in LinkedAccountsStore.BuildSnapshot().Links.Keys) all[u] = "";
            foreach (KeyValuePair<string, GlobalDiscordLink> kv in LinkedAccountsStore.AllGlobalLinks()) all[kv.Key] = "";
            lock (_offerLock) foreach (Offer o in _offers.Values) all[o.Username] = "";
            var keys = new List<string>(all.Keys);
            foreach (string u in keys) all[u] = StateOf(u);
            return all;
        }

        public static void LinksCommand(string[] args, Action<string> reply)
        {
            string sub = args != null && args.Length > 1 ? args[1].ToLowerInvariant() : "status";
            switch (sub)
            {
                case "status":
                    if (args.Length > 2) { DescribeOne(args[2], reply); return; }
                    Summary(reply);
                    return;
                case "migrate":
                    bool dry = args.Length > 2 && string.Equals(args[2], "--dry-run", StringComparison.OrdinalIgnoreCase);
                    if (!dry)
                    {
                        reply("Nothing is migrated in bulk: a player approves this server on Colony Nexus Global and accepts in game,");
                        reply("and a legacy link to the same Discord is then governed by that link; one to another Discord is dropped.");
                        reply("See what that means for each account with: kmh links migrate --dry-run");
                        return;
                    }
                    DryRun(reply);
                    return;
                default:
                    reply("Usage: kmh links status [user] | kmh links migrate --dry-run");
                    return;
            }
        }

        private static void Summary(Action<string> reply)
        {
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (string s in States().Values) if (s.Length > 0) counts[s] = counts.TryGetValue(s, out int n) ? n + 1 : 1;
            reply("=== Discord links ===");
            reply($"  Legacy code linking: {(LegacyAllowed ? "ON" : "OFF")} (Discord.LegacyCodeLinking in DiscordConfig.json)");
            foreach (string s in new[] { StateLegacy, StateAdopted, StateConfirmed, StatePending, StateSuspended, StateConflict, StateDeclined })
                reply($"  {s,-10} {(counts.TryGetValue(s, out int n) ? n : 0)}");
            reply("One account: kmh links status <user>");
        }

        private static void DescribeOne(string user, Action<string> reply)
        {
            string state = StateOf(user);
            if (state.Length == 0) { reply($"'{user}' has no Discord link on this server."); return; }
            reply($"'{user}': {state}");
            if (LinkedAccountsStore.TryGetLink(user, out string display))
                reply($"  legacy link: {display} ({LinkedAccountsStore.DiscordIdFor(user)})" + (LegacyAllowed ? "" : " - not used, legacy code linking is off"));
            GlobalDiscordLink g = LinkedAccountsStore.GlobalLinkFor(user);
            if (g != null && g.IsAccepted)
            {
                long account = Now - g.AccountVerifiedAtUnix, checkedAgo = Now - g.DiscordCheckedAtUnix;
                reply($"  verified link: {Shown(g.DiscordUsername, g.Snowflake)}; account proved {account / 60} min ago"
                    + (account > AccountFreshSeconds ? " (expired until the player joins again)" : "")
                    + $", Discord confirmed {checkedAgo / 60} min ago"
                    + (g.IsSuspended ? $"; PAUSED {(Now - g.SuspendedAtUnix) / 60} min ago - Colony Nexus Global stopped confirming it here" : ""));
            }
        }

        private static void DryRun(Action<string> reply)
        {
            reply("=== kmh links migrate --dry-run (nothing is changed) ===");
            foreach (KeyValuePair<string, string> kv in States())
            {
                string what = kv.Value == StateLegacy ? "keeps its legacy link until the player accepts a verified one"
                            : kv.Value == StateAdopted ? "the verified link names the legacy Discord; the legacy link no longer acts on its own"
                            : kv.Value == StateConfirmed ? "uses its verified link"
                            : kv.Value == StatePending ? "waits for the player to answer in game"
                            : kv.Value == StateSuspended ? "paused: Global stopped confirming it; asked again on the next join, removed by a join without Discord"
                            : kv.Value == StateConflict ? "a legacy link to another Discord is left from an older build; it is ignored and goes on the next acceptance"
                            : kv.Value == StateDeclined ? "the player declined the verified link here" : "";
                if (what.Length > 0) reply($"  {kv.Key}: {kv.Value} - {what}");
            }
        }
    }
}
