using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Features.Global
{
    // Verified with Global's public key, so a join needs no call to Global and survives an outage.
    internal sealed class KmhJoinTicket
    {
        public const int Version2 = 2;

        public string PlayerGlobalId = "", Username = "", ServerId = "", Nonce = "", KeyFingerprint = "", Signature = "";
        public long IssuedAtUnix, ExpiresAtUnix;

        // Version 2 says only whether a Discord is linked, never which, and is bound to the session that asked for it.
        public int Version = 1;
        public bool DiscordLinked;
        public long DiscordLinkedAtUnix;
        public string SessionNonce = "";

        public byte[] Canonical() => Version == Version2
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
            };
        }

        private static string Str(JObject o, string name) => o[name] is JValue v && v.Type == JTokenType.String ? (string)v ?? "" : "";

        private static long Num(JObject o, string name)
        {
            if (!(o[name] is JValue v) || v.Type != JTokenType.Integer) return 0;
            try { return (long)v; } catch (OverflowException) { return 0; }
        }

        // A v1 ticket carries none of the v2 fields, and a v2 one always names the session it was issued for.
        internal bool DiscordFieldsWellFormed()
        {
            if (Version != Version2) return !DiscordLinked && DiscordLinkedAtUnix == 0 && SessionNonce.Length == 0;
            if (SessionNonce.Length < 16 || SessionNonce.Length > 128) return false;
            foreach (char c in SessionNonce)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')) return false;
            return true;
        }
    }

    internal enum TicketResult { Ok, NoKey, BadSignature, Expired, WrongAudience, Replayed, Malformed, WrongSession }

    // One place decides what "verified" means, so admission and later callers cannot disagree.
    internal static class KmhJoinTicketVerifier
    {
        // A ticket lives two minutes, so this covers that window many times over.
        private const int MaxSeenNonces = 4096;

        private static readonly object _lock = new object();
        private static readonly HashSet<string> _seen = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Queue<string> _order = new Queue<string>();

        // Small, because it only has to cover clock skew between Global and this machine, not a retry window.
        private const int SkewSeconds = 60;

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
                default:                         return "KMH-CON-400 malformed ticket";
            }
        }

        public static TicketResult Verify(KmhJoinTicket t, string myServerId, DateTimeOffset now) => Verify(t, myServerId, now, "");

        // sessionNonce is the one this server sent this session; a v2 ticket naming any other was asked for elsewhere.
        public static TicketResult Verify(KmhJoinTicket t, string myServerId, DateTimeOffset now, string sessionNonce)
        {
            if (t == null || t.PlayerGlobalId.Length == 0 || t.Nonce.Length == 0 || t.Signature.Length == 0)
                return TicketResult.Malformed;
            if ((t.Version != 1 && t.Version != KmhJoinTicket.Version2) || !t.DiscordFieldsWellFormed()) return TicketResult.Malformed;

            // Audience before signature, so a misconfigured server does not read as an attack.
            if (!string.Equals(t.ServerId, myServerId, StringComparison.Ordinal)) return TicketResult.WrongAudience;

            long unix = now.ToUnixTimeSeconds();
            if (t.ExpiresAtUnix <= unix || t.IssuedAtUnix > unix + SkewSeconds) return TicketResult.Expired;

            string key = KmhDirectoryKey.PublicKey;
            if (string.IsNullOrEmpty(key)) return TicketResult.NoKey;
            if (!string.IsNullOrEmpty(t.KeyFingerprint)
             && !string.Equals(t.KeyFingerprint, KmhDirectoryKey.Fingerprint, StringComparison.Ordinal))
            {
                KmhDirectoryKey.NoteForeignKey(t.KeyFingerprint);
                return TicketResult.BadSignature;
            }

            if (!KmhGlobalSigning.Verify(key, t.Canonical(), t.Signature)) return TicketResult.BadSignature;

            if (t.Version == KmhJoinTicket.Version2 && (string.IsNullOrEmpty(sessionNonce)
                || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                       System.Text.Encoding.UTF8.GetBytes(t.SessionNonce), System.Text.Encoding.UTF8.GetBytes(sessionNonce))))
                return TicketResult.WrongSession;
            // A session that was sent a nonce takes only a ticket bound to it; an unbound v1 one could come from another game.
            if (t.Version != KmhJoinTicket.Version2 && !string.IsNullOrEmpty(sessionNonce)) return TicketResult.WrongSession;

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
        }
    }
}
