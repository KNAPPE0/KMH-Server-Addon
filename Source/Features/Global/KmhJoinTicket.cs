using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Features.Global
{
    // Verified with Global's public key, so a join needs no call to Global and survives an outage.
    internal sealed class KmhJoinTicket
    {
        public const int Version2 = 2;
        // Also names the address the player's game reached; when Global could not match it, this server must.
        public const int Version3 = 3;

        public string PlayerGlobalId = "", Username = "", ServerId = "", Nonce = "", KeyFingerprint = "", Signature = "";
        public long IssuedAtUnix, ExpiresAtUnix;

        // Version 2 says only whether a Discord is linked, never which, and is bound to the session that asked for it.
        public int Version = 1;
        public bool DiscordLinked;
        public long DiscordLinkedAtUnix;
        public string SessionNonce = "";
        public string Reached = "";
        public bool ReachChecked;

        // Bound to a session, as v2 and v3 are.
        public bool SessionBound => Version == Version2 || Version == Version3;

        public byte[] Canonical() => Version == Version3
            ? KmhCanonicalPayload.For(KmhSigningDomains.JoinTicketV3)
                .Add(PlayerGlobalId)
                .Add(Username)
                .Add(ServerId)
                .Add(IssuedAtUnix)
                .Add(ExpiresAtUnix)
                .Add(Nonce)
                .Add(DiscordLinked == true ? 1 : 0)
                .Add(DiscordLinkedAtUnix)
                .Add(SessionNonce)
                .Add(Reached)
                .Add(ReachChecked == true ? 1 : 0)
                .Build()
            : Version == Version2
            ? KmhCanonicalPayload.For(KmhSigningDomains.JoinTicketV2)
                .Add(PlayerGlobalId)
                .Add(Username)
                .Add(ServerId)
                .Add(IssuedAtUnix)
                .Add(ExpiresAtUnix)
                .Add(Nonce)
                .Add(DiscordLinked == true ? 1 : 0)
                .Add(DiscordLinkedAtUnix)
                .Add(SessionNonce)
                .Build()
            : KmhCanonicalPayload.For(KmhSigningDomains.JoinTicket)
                .Add(PlayerGlobalId)
                .Add(Username)
                .Add(ServerId)
                .Add(IssuedAtUnix)
                .Add(ExpiresAtUnix)
                .Add(Nonce)
                .Build();

        // Client data: a wrong-typed field reads as empty and fails as Malformed instead of throwing.
        public static KmhJoinTicket Parse(JObject o)
        {
            if (o == null) return null;
            long version = o["version"] == null ? 1 : Num(o, "version");
            return new KmhJoinTicket
            {
                PlayerGlobalId = Str(o, "player_global_id"),
                Username       = Str(o, "username"),
                ServerId       = Str(o, "server_id"),
                IssuedAtUnix   = Num(o, "issued_at"),
                ExpiresAtUnix  = Num(o, "expires_at"),
                Nonce          = Str(o, "nonce"),
                KeyFingerprint = Str(o, "key_fingerprint"),
                Signature      = Str(o, "signature"),
                Version        = version > 0 && version <= int.MaxValue ? (int)version : 0,
                DiscordLinked       = o["discord_linked"] is JValue b && b.Type == JTokenType.Boolean && (bool)b,
                DiscordLinkedAtUnix = Num(o, "discord_linked_at"),
                SessionNonce        = Str(o, "session_nonce"),
                Reached             = Str(o, "reached"),
                ReachChecked        = o["reach_checked"] is JValue r && r.Type == JTokenType.Boolean && (bool)r,
            };
        }

        private static string Str(JObject o, string name) => o[name] is JValue v && v.Type == JTokenType.String ? (string)v ?? "" : "";

        private static long Num(JObject o, string name)
        {
            if (!(o[name] is JValue v) || v.Type != JTokenType.Integer) return 0;
            try { return (long)v; } catch (OverflowException) { return 0; }
        }

        // A v1 ticket carries none of the later fields, a v2 none of v3's, and both always name the session they were issued for.
        internal bool DiscordFieldsWellFormed()
        {
            if (!SessionBound) return !DiscordLinked && DiscordLinkedAtUnix == 0 && SessionNonce.Length == 0 && Reached.Length == 0 && !ReachChecked;
            if (Version == Version2 && (Reached.Length > 0 || ReachChecked)) return false;
            if (Version == Version3 && !ReachChecked && Reached.Length == 0) return false;
            if (SessionNonce.Length < 16 || SessionNonce.Length > 128) return false;
            foreach (char c in SessionNonce)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')) return false;
            return true;
        }
    }

    internal enum TicketResult { Ok, NoKey, BadSignature, Expired, WrongAudience, Replayed, Malformed, WrongSession, WrongAddress }

    // One place decides what "verified" means, so admission and later callers cannot disagree.
    internal static class KmhJoinTicketVerifier
    {
        // A ticket lives two minutes, so this covers that window many times over.
        private const int MaxSeenNonces = 4096;

        private static readonly object _lock = new object();
        private static readonly HashSet<string> _seen = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Queue<string> _order = new Queue<string>();

        // Global's own heartbeat window: a server it still lists must not refuse every ticket for a slow clock.
        internal const int SkewSeconds = 120;
        // A clock this far behind is told to the owner once, before it reaches the point of refusing everyone.
        private const int SkewWarnSeconds = 30;
        private static int _clockWarned;

        // Only for a ticket Global really signed: a forged time must not send an owner chasing the clock.
        private static void NoteClockBehind(long aheadSeconds)
        {
            if (System.Threading.Interlocked.Exchange(ref _clockWarned, 1) != 0) return;
            Diagnostics.ServerLog.Warn($"Global: this server's clock is about {aheadSeconds} s behind Colony Nexus Global's. "
                + $"Past {SkewSeconds} s every player's sign-in is refused as expired; check the system time service.");
        }

        public static string Describe(TicketResult r)
        {
            switch (r)
            {
                case TicketResult.Ok:            return "verified";
                case TicketResult.NoKey:         return "KMH-CON-404 Global's key is not known here yet";
                case TicketResult.BadSignature:  return "KMH-CON-400 signature does not verify";
                case TicketResult.Expired:       return "KMH-CON-401 ticket expired";
                case TicketResult.Replayed:      return "KMH-CON-402 ticket already used";
                case TicketResult.WrongAudience: return "KMH-CON-403 ticket is for another server";
                case TicketResult.WrongSession:  return "KMH-CON-405 ticket is for another session";
                case TicketResult.WrongAddress:  return "KMH-CON-406 ticket is for a connection to another address";
                default:                         return "KMH-CON-400 malformed ticket";
            }
        }

        public static TicketResult Verify(KmhJoinTicket t, string myServerId, DateTimeOffset now) => Verify(t, myServerId, now, "");

        // sessionNonce is the one this server sent this session; a v2 ticket naming any other was asked for elsewhere.
        // reachedIsMine answers for a v3 address Global could not match; without it such a ticket is refused.
        public static TicketResult Verify(KmhJoinTicket t, string myServerId, DateTimeOffset now, string sessionNonce,
                                          Func<string, bool> reachedIsMine = null)
        {
            if (t == null || t.PlayerGlobalId.Length == 0 || t.Nonce.Length == 0 || t.Signature.Length == 0)
                return TicketResult.Malformed;
            if ((t.Version != 1 && !t.SessionBound) || !t.DiscordFieldsWellFormed()) return TicketResult.Malformed;

            // Audience before signature, so a misconfigured server does not read as an attack.
            if (!string.Equals(t.ServerId, myServerId, StringComparison.Ordinal)) return TicketResult.WrongAudience;

            long unix = now.ToUnixTimeSeconds();
            long ahead = t.IssuedAtUnix - unix;
            if (t.ExpiresAtUnix <= unix || ahead > SkewSeconds)
            {
                if (ahead > SkewSeconds && KmhDirectoryKey.PublicKey.Length > 0
                    && KmhGlobalSigning.Verify(KmhDirectoryKey.PublicKey, t.Canonical(), t.Signature)) NoteClockBehind(ahead);
                return TicketResult.Expired;
            }

            string key = KmhDirectoryKey.PublicKey;
            if (string.IsNullOrEmpty(key)) return TicketResult.NoKey;
            if (!string.IsNullOrEmpty(t.KeyFingerprint)
             && !string.Equals(t.KeyFingerprint, KmhDirectoryKey.Fingerprint, StringComparison.Ordinal))
            {
                KmhDirectoryKey.NoteForeignKey(t.KeyFingerprint);
                return TicketResult.BadSignature;
            }

            if (!KmhGlobalSigning.Verify(key, t.Canonical(), t.Signature)) return TicketResult.BadSignature;
            if (ahead > SkewWarnSeconds) NoteClockBehind(ahead);

            if (t.SessionBound && (string.IsNullOrEmpty(sessionNonce)
                || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                       System.Text.Encoding.UTF8.GetBytes(t.SessionNonce), System.Text.Encoding.UTF8.GetBytes(sessionNonce))))
                return TicketResult.WrongSession;
            // A session that was sent a nonce takes only a ticket bound to it; an unbound v1 one could come from another game.
            if (!t.SessionBound && !string.IsNullOrEmpty(sessionNonce)) return TicketResult.WrongSession;
            // A relaying server's address is not one of this server's, so a ticket asked for over it is refused here.
            if (t.Version == KmhJoinTicket.Version3 && !t.ReachChecked && (reachedIsMine == null || !reachedIsMine(t.Reached)))
                return TicketResult.WrongAddress;

            // Last, so a forged ticket cannot burn a nonce a real one would have used.
            lock (_lock)
            {
                if (!_seen.Add(t.Nonce)) return TicketResult.Replayed;
                _order.Enqueue(t.Nonce);
                while (_order.Count > MaxSeenNonces) _seen.Remove(_order.Dequeue());
            }
            return TicketResult.Ok;
        }

        internal static void ResetForTest()
        {
            lock (_lock) { _seen.Clear(); _order.Clear(); }
            System.Threading.Volatile.Write(ref _clockWarned, 0);
        }
    }
}
