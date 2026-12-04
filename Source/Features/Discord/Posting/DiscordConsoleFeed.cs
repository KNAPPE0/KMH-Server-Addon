using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.Features.Discord
{
    internal static class DiscordConsoleFeed
    {
        private static readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();
        private static int _dropped;
        private const int MaxQueued = 1000;        // cap so an unconfigured channel can't grow memory unbounded
        private const int MaxLinesPerFlush = 40;   // don't dump a huge backlog in one tick
        private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(3);

        private static volatile bool _enabled;     // mirrors config each tick; gates the tee cheaply
        private static bool _hooked;
        private static Action<object, Printer.Verbosity> _msgWrap, _warnWrap, _errWrap, _titleWrap;
        private static CancellationTokenSource _cts;

        public static void Start()
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
            Task.Run(() => RunLoop(_cts.Token));
        }

        public static void Stop() { _cts?.Cancel(); _cts = null; }

        private static async Task RunLoop(CancellationToken ct)
        {
            // Waits for RWT's Main to bring up its Printer, since there is nothing to hook before that.
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
            catch (TaskCanceledException) { return; }

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    DiscordConfig cfg = DiscordBridge.Config;
                    _enabled = cfg != null && cfg.ConsoleLiveFeed;
                    if (_enabled)
                    {
                        EnsureHooked();
                        Flush(cfg);
                    }
                }
                catch (Exception ex) { ServerLog.Warn($"Console feed tick failed: {ex.Message}"); }

                try { await Task.Delay(FlushInterval, ct).ConfigureAwait(false); }
                catch (TaskCanceledException) { return; }
            }
        }

        // Hooked once, because re-hooking stacks wrappers and fights ConsoleExecutor's own capture.
        private static void EnsureHooked()
        {
            if (_hooked) return;
            Printer p = Printer.Instance;
            if (p == null) return;

            Action<object, Printer.Verbosity> innerMsg = p.OnMessage, innerWarn = p.OnWarning, innerErr = p.OnError, innerTitle = p.OnTitle;
            _msgWrap   = (o, v) => { Enqueue(o, "",        v); innerMsg?.Invoke(o, v); };
            _warnWrap  = (o, v) => { Enqueue(o, "[warn] ", v); innerWarn?.Invoke(o, v); };
            _errWrap   = (o, v) => { Enqueue(o, "[err]  ", v); innerErr?.Invoke(o, v); };
            _titleWrap = (o, v) => { Enqueue(o, "",        v); innerTitle?.Invoke(o, v); };   // KMH lines + RWT command output
            p.OnMessage = _msgWrap; p.OnWarning = _warnWrap; p.OnError = _errWrap; p.OnTitle = _titleWrap;
            _hooked = true;
            ServerLog.Info("Discord: live console feed hooked");
        }

        private static void Enqueue(object o, string prefix, Printer.Verbosity v)
        {
            if (!_enabled || o == null) return;
            if (!PassesVerbosity(v)) return;
            string formatted = FeedLine(o.ToString(), prefix);
            if (formatted == null) return;
            if (_queue.Count >= MaxQueued) { _queue.TryDequeue(out _); _dropped++; }
            _queue.Enqueue(formatted);
        }

        internal static string FeedLine(string line, string prefix)
        {
            if (string.IsNullOrEmpty(line)) return null;
            // Only Colony Nexus's own Discord lines are skipped, so a player cannot hide theirs by typing "Discord:".
            if (line.StartsWith(Constants.LogPrefix + " Discord:", StringComparison.Ordinal)) return null;
            // Console lines can carry player chat: a ping would ride out to the admin channel, and a newline would forge a line.
            return prefix + DiscordText.NoFenceBreak(DiscordText.NoMentions(DiscordText.OneLine(line)));
        }

        // Mirrors RWT's own filter, so Discord never receives a line the server console would have suppressed.
        internal static bool PassesVerbosity(Printer.Verbosity v)
        {
            int configured;
            try { configured = Master.ServerConfig?.Verbosity ?? 0; }
            catch { configured = 0; }
            switch (v)
            {
                case Printer.Verbosity.Verbose: return configured >= 1;
                case Printer.Verbosity.Extreme: return configured >= 2;
                case (Printer.Verbosity)3:      return configured >= 3;   // Ludicrous, a name the RT reference build predates
                default:                        return true;
            }
        }

        private static void Flush(DiscordConfig cfg)
        {
            if (_queue.IsEmpty) return;
            ulong ch = cfg.AdminChannelId;
            if (ch == 0) { while (_queue.TryDequeue(out _)) { } return; } // no channel - drain, never accumulate
            // The last flush is still posting; these lines wait in the bounded queue so order holds.
            if (_posting != null && !_posting.IsCompleted) return;

            var lines = new List<string>();
            while (lines.Count < MaxLinesPerFlush && _queue.TryDequeue(out string line)) lines.Add(line);
            if (_dropped > 0) { lines.Add($"…({_dropped} earlier lines dropped)"); _dropped = 0; }
            List<string> blocks = Blocks(lines, BlockChars);
            if (blocks.Count > 0) _posting = Task.Run(() => PostInOrderAsync(ch, blocks));
        }

        private static Task _posting;
        internal const int BlockChars = 1900;

        private static async Task PostInOrderAsync(ulong ch, List<string> blocks)
        {
            foreach (string b in blocks)
            {
                try { await DiscordBridge.PostToChannelAsync(ch, Block(b)).ConfigureAwait(false); }
                catch (Exception ex) { ServerLog.Verbose($"Console feed: post failed: {ex.Message}"); }
            }
        }

        // A stack trace can be one line of thousands of chars, so long lines are cut into pieces that fit.
        internal static List<string> Blocks(IEnumerable<string> lines, int max)
        {
            var blocks = new List<string>();
            var sb = new StringBuilder();
            foreach (string raw in lines)
            {
                string rest = raw ?? "";
                do
                {
                    int take = Math.Min(rest.Length, max - 1);
                    if (take > 0 && take < rest.Length && char.IsHighSurrogate(rest[take - 1])) take--;
                    string piece = rest.Substring(0, take);
                    rest = rest.Substring(take);
                    if (sb.Length > 0 && sb.Length + piece.Length + 1 > max) EndBlock(blocks, sb);
                    sb.Append(piece).Append('\n');
                }
                while (rest.Length > 0);
            }
            EndBlock(blocks, sb);
            return blocks;
        }

        private static void EndBlock(List<string> blocks, StringBuilder sb)
        {
            string block = sb.ToString();
            sb.Clear();
            if (!string.IsNullOrWhiteSpace(block)) blocks.Add(block);
        }

        internal static string Block(string body) => $"```\n{DiscordText.NoFenceBreak(body).TrimEnd()}\n```";
    }
}
