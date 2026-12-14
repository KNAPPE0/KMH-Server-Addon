using System;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.Features.Discord
{
    // The bot filter one way and the "[Discord] " username filter the other are what stop the relay looping.
    internal static class DiscordChatBridge
    {
        private const string DiscordTagPrefix = "[Discord] ";

        public static bool IsEnabled
        {
            get
            {
                DiscordConfig cfg = DiscordBridge.Config;
                return cfg != null && cfg.IsEnabled && cfg.ChatBridgeChannelId != 0;
            }
        }

        public static void RelayInGameToDiscord(string username, string message)
        {
            if (!IsEnabled)                                                                return;
            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(message))           return;
            if (username.StartsWith(DiscordTagPrefix, StringComparison.Ordinal))           return;
            message = Util.KmhSafe.Clip(message, 1500);

            EnqueueOrdered(DiscordBridge.Config.ChatBridgeChannelId, RelayLine(username, message));
        }

        // One drain loop awaits each post, or concurrent sends and rate-limit wakeups reorder chat.
        internal const int MaxOutbound = 200;
        private static readonly System.Collections.Concurrent.ConcurrentQueue<string> _outbound = new System.Collections.Concurrent.ConcurrentQueue<string>();
        private static int _draining, _dropped;

        private static void EnqueueOrdered(ulong channel, string line)
        {
            if (_outbound.Count >= MaxOutbound) { System.Threading.Interlocked.Increment(ref _dropped); return; }
            _outbound.Enqueue(line);
            if (System.Threading.Interlocked.CompareExchange(ref _draining, 1, 0) == 0)
                System.Threading.Tasks.Task.Run(() => DrainAsync(channel));
        }

        private static async System.Threading.Tasks.Task DrainAsync(ulong channel)
        {
            try
            {
                for (string batch = TakeBatch(); batch != null; batch = TakeBatch())
                {
                    try { await DiscordBridge.PostToChannelAsync(channel, batch).ConfigureAwait(false); }
                    catch (Exception ex) { ServerLog.Verbose($"ChatBridge: in-game -> Discord post failed: {ex.Message}"); }
                }
            }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _draining, 0);
                if (!_outbound.IsEmpty && System.Threading.Interlocked.CompareExchange(ref _draining, 1, 0) == 0)
                    _ = System.Threading.Tasks.Task.Run(() => DrainAsync(channel));
            }
        }

        internal static string TakeBatch()
        {
            var sb = new System.Text.StringBuilder();
            while (_outbound.TryPeek(out string next) && (sb.Length == 0 || sb.Length + next.Length + 1 <= 1900))
            {
                _outbound.TryDequeue(out next);
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(next);
            }
            int lost = System.Threading.Interlocked.Exchange(ref _dropped, 0);
            if (lost > 0) sb.Append(sb.Length > 0 ? "\n" : "").Append($"…({lost} line(s) dropped)");
            return sb.Length == 0 ? null : sb.ToString();
        }

        internal static void EnqueueForTest(string line) => _outbound.Enqueue(line);
        internal static void ResetQueueForTest() { while (_outbound.TryDequeue(out _)) { } _dropped = 0; }

        // RWT chat is rich text: one line, every tag opener broken, or a Discord member can forge a CONSOLE line.
        internal static string ForRwtChat(string s, int max)
        {
            string one = DiscordText.OneLine(s ?? "");
            var sb = new System.Text.StringBuilder(one.Length + 8);
            foreach (char c in one)
            {
                sb.Append(c);
                if (c == '<' || c == '[' || c == '&') sb.Append('\u200B');
            }
            return Util.KmhSafe.Clip(sb.ToString(), max);
        }

        // One line and no mentions, or a pasted newline forges a second message under someone else's name.
        internal static string RelayLine(string username, string message)
            => $"**{DiscordText.SafeName(username)}**: {DiscordText.SafeRelayBody(message)}";

        internal static int AskedForTest;

        public static void RelayDiscordToInGame(string displayName, string message)
        {
            System.Threading.Interlocked.Increment(ref AskedForTest);
            if (!IsEnabled)                                                          return;
            if (string.IsNullOrEmpty(displayName) || string.IsNullOrEmpty(message))  return;

            try
            {
                PKT_Chat pkt = new PKT_Chat
                {
                    Username  = DiscordTagPrefix + ForRwtChat(displayName, 32),
                    Message   = ForRwtChat(message, 256),
                    IsCommand = false,
                };

                int sent = 0;
                foreach (TCPNetwork.ServerClient c in Network.ServerClients.Keys)
                {
                    if (c?.IsVerified != true || c.Listener == null) continue;
                    try
                    {
                        c.Listener.EnqueuePacket(RwtCompat.ChatHeader, pkt);
                        sent++;
                    }
                    catch { /* per-client send failure shouldn't abort the broadcast */ }
                }
                ServerLog.Verbose($"ChatBridge: relayed Discord -> in-game to {sent} client(s)");
            }
            catch (Exception ex)
            {
                ServerLog.Warn($"ChatBridge: Discord -> in-game relay threw: {ex.Message}");
            }
        }
    }
}
