using System;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Util
{
    // Each post, cancel, bid or fill costs several durable writes and a board broadcast.
    internal static class KmhTradeThrottle
    {
        internal const int MaxChangesPerWindow = 20, WindowSeconds = 60;
        internal const string Refusal = "You're changing that board too quickly - wait a moment.";

        private static readonly object _lock = new object();
        private static readonly KmhRateWindow _window = new KmhRateWindow();

        internal static bool Allow(string user, string board, long nowTicks)
        {
            if (string.IsNullOrEmpty(user)) return true;
            lock (_lock) return _window.Allow(user + "|" + board, nowTicks, MaxChangesPerWindow, WindowSeconds);
        }

        internal static Action<ServerClient, KmhEnvelope> Wrap(string board, Action<ServerClient, KmhEnvelope> handler)
            => (client, env) =>
            {
                string user = client?.GetData<UserFile>()?.Username;
                if (!Allow(user, board, DateTime.UtcNow.Ticks)) { KmhRouter.Notify(client, "negative", Refusal); return; }
                handler(client, env);
            };

        internal static void ResetForTest() { lock (_lock) _window.Clear(); }
    }
}
