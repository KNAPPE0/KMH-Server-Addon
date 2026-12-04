using System;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Features.Global
{
    // One reading of Global's answers and one way to stamp a signed body, shared by every service that calls it.
    internal static class GlobalReply
    {
        // Never null: an HTTP failure Global did not name is still a code a client can show and an op can record.
        public static string Why(GlobalCallResult r)
            => r == null ? "no response" : r.Unreachable ? "global unreachable"
             : string.IsNullOrEmpty(r.ErrorCode) ? $"http.{r.Status}" : r.ErrorCode;

        public static string ValueOf(JToken body, string key)
        {
            JToken t = body?[key];
            return t == null || t.Type == JTokenType.Null ? "" : t.ToString();
        }

        // 0 for anything that is not a number: a malformed display field must not fail the call that carried it.
        public static long LongOf(JToken body, string key)
        {
            JToken t = body?[key];
            if (t == null || t.Type == JTokenType.Null) return 0;
            try { return (long)t; } catch { return 0; }
        }

        public static bool BoolOf(JToken body, string key)
        {
            JToken t = body?[key];
            if (t == null || t.Type == JTokenType.Null) return false;
            try { return (bool)t; } catch { return false; }
        }

        public static long NowUnix() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        public static string Nonce() => Guid.NewGuid().ToString("N");
        public static int Generation() => GlobalConfig.Current.SigningGeneration;
        public static string ServerId() => KmhServerIdentity.Id;
    }
}
