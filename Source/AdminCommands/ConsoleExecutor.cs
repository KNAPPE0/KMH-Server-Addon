using System;
using System.Linq;
using System.Text;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.AdminCommands
{
    internal static class ConsoleExecutor
    {
        // Printer is a global singleton, so two concurrent runs would tangle each other's capture.
        private static readonly object _lock = new object();

        // Only Discord runs commands through here, so whatever it reaches was not typed at this machine's console.
        [ThreadStatic] private static bool _remote;
        internal static bool Remote => _remote;

        internal static void AsRemote(Action run)
        {
            bool was = _remote;
            _remote = true;
            try { run(); } finally { _remote = was; }
        }

        public static string Run(string commandLine)
        {
            if (string.IsNullOrWhiteSpace(commandLine)) return "(empty command)";

            StringBuilder buf = new StringBuilder();

            lock (_lock)
            {
                Printer p = Printer.Instance;
                if (p == null) return "(no console available)";

                Action<object, Printer.Verbosity> oMsg = p.OnMessage, oWarn = p.OnWarning, oErr = p.OnError, oTitle = p.OnTitle;
                Action<object, Printer.Verbosity> wMsg   = (o, m) => { Capture(o, m); oMsg?.Invoke(o, m); };
                Action<object, Printer.Verbosity> wWarn  = (o, m) => { Capture(o, m); oWarn?.Invoke(o, m); };
                Action<object, Printer.Verbosity> wErr   = (o, m) => { Capture(o, m); oErr?.Invoke(o, m); };
                Action<object, Printer.Verbosity> wTitle = (o, m) => { Capture(o, m); oTitle?.Invoke(o, m); };

                try
                {
                    p.OnMessage = wMsg; p.OnWarning = wWarn; p.OnError = wErr; p.OnTitle = wTitle;
                    _sink = buf;
                    AsRemote(() => Dispatch(commandLine.Trim()));
                }
                catch (Exception ex)
                {
                    buf.AppendLine($"[command threw] {ex.Message}");
                    ServerLog.Warn($"Console-run '{commandLine}' threw: {ex.Message}");
                }
                finally
                {
                    _sink = null;
                    // Only our own wrappers come off, so a feed hooked during the run stays hooked.
                    if (p.OnMessage == wMsg) p.OnMessage = oMsg;
                    if (p.OnWarning == wWarn) p.OnWarning = oWarn;
                    if (p.OnError == wErr) p.OnError = oErr;
                    if (p.OnTitle == wTitle) p.OnTitle = oTitle;
                }
            }

            string outp = buf.ToString().TrimEnd();
            return string.IsNullOrEmpty(outp) ? "(command produced no output)" : outp;
        }

        // Per thread: other threads' lines aren't this command's output, and a shared builder could throw in a packet handler.
        [ThreadStatic] private static StringBuilder _sink;

        internal static void Capture(object o, Printer.Verbosity v)
        {
            try
            {
                StringBuilder s = _sink;
                if (s != null && o != null && Features.Discord.DiscordConsoleFeed.PassesVerbosity(v)) s.AppendLine(o.ToString());
            }
            catch { }
        }

        internal static string CaptureForTest(Action onThisThread, Action onOtherThread)
        {
            var buf = new StringBuilder();
            _sink = buf;
            try { onThisThread(); System.Threading.Tasks.Task.Run(onOtherThread).Wait(5000); }
            finally { _sink = null; }
            return buf.ToString();
        }

        // Mirrors RWT's CMD_Base.ParseCommand, which is private and so cannot be called.
        private static void Dispatch(string input)
        {
            int sp = input.IndexOf(' ');
            string prefix = (sp < 0 ? input : input.Substring(0, sp)).ToLowerInvariant();
            string rest   = sp < 0 ? string.Empty : input.Substring(sp + 1);

            CMD_Base.CommandParameters = string.IsNullOrEmpty(rest)
                ? Array.Empty<string>()
                : rest.Split(' ');

            CMD_Base cmd = CMD_Base.Commands?.FirstOrDefault(c =>
                string.Equals(c?.Prefix, prefix, StringComparison.OrdinalIgnoreCase));

            if (cmd == null)
            {
                Printer.Warning($"Command '{prefix}' was not found. Type 'help' for the list.");
                return;
            }

            int paramCount = CMD_Base.CommandParameters.Length;
            if (cmd.ParameterCount == paramCount || cmd.ParameterCount == 0 || cmd.ParameterCount == -1)
                cmd.Action();
            else
                Printer.Warning($"Wrong parameter count for '{cmd.Prefix}' (expected {cmd.ParameterCount}, got {paramCount}).");
        }
    }
}
