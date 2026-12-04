using System;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Setup
{
    // Answers file first, then the keyboard; unattended runs take the default. Secrets never reach the log.
    internal sealed class SetupIo : IDisposable
    {
        private readonly JObject _answers;
        private readonly bool _unattended;
        private StreamWriter _log;
        public string LogPath { get; private set; }

        public SetupIo(JObject answers, bool unattended)
        {
            _answers = answers ?? new JObject();
            _unattended = unattended;
        }

        public void OpenLog(string dir)
        {
            try
            {
                string logs = Path.Combine(dir, "Logs");
                Directory.CreateDirectory(logs);
                LogPath = Path.Combine(logs, $"setup-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log");
                _log = new StreamWriter(LogPath, append: true, new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch { _log = null; }
        }

        public void Log(string text) { try { _log?.WriteLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z {text}"); } catch { } }

        public void Say(string text = "") { Console.WriteLine(text); Log(text); }

        public void Title(string text)
        {
            Say();
            Say(text);
            Say(new string('-', Math.Min(78, text.Length)));
        }

        public void Ok(string text) => Say("  [ok]   " + text);
        public void Warn(string text) => Say("  [warn] " + text);
        public void Fail(string text) => Say("  [fail] " + text);
        public void Info(string text) => Say("         " + text);

        private bool TryAnswer(string key, out string value)
        {
            value = null;
            JToken t = key == null ? null : _answers.SelectToken(key);
            if (t == null || t.Type == JTokenType.Null) return false;
            value = t.Type == JTokenType.Boolean ? ((bool)t ? "yes" : "no") : t.ToString();
            return true;
        }

        // Piped or redirected answers may start with a byte-order mark, which the console's code page alone reads as text.
        private static TextReader _input;

        private static string ReadLine()
        {
            _input ??= Console.IsInputRedirected ? new StreamReader(Console.OpenStandardInput(), Console.InputEncoding, true) : Console.In;
            return _input.ReadLine()?.Trim();
        }

        public string Ask(string key, string question, string def, Func<string, string> problemWith = null)
        {
            while (true)
            {
                string value;
                if (TryAnswer(key, out value)) Console.WriteLine($"{question}: {value}");
                else if (_unattended) { value = def; Console.WriteLine($"{question}: {value}"); }
                else
                {
                    Console.Write($"{question}{(string.IsNullOrEmpty(def) ? "" : $" [{def}]")}: ");
                    value = ReadLine();
                    // Closed input (a panel, cron, ssh with no terminal) is not Enter: taking every default silently is unsafe.
                    if (value == null) throw new SetupAbort("No input to answer with. Run setup in a terminal, or give it --answers <file> and --yes.");
                    if (value.Length == 0) value = def;
                }
                string problem = problemWith?.Invoke(value ?? "");
                if (problem == null) { Log($"answer {key ?? question}: {value}"); return value ?? ""; }
                Say("  " + problem);
                if (_unattended || TryAnswer(key, out _)) throw new SetupAbort($"{key}: {problem}");
            }
        }

        public bool YesNo(string key, string question, bool def)
        {
            string v = Ask(key, question + " (y/n)", def ? "y" : "n", s =>
            {
                string l = s.ToLowerInvariant();
                return l == "y" || l == "yes" || l == "n" || l == "no" || l == "true" || l == "false" ? null : "Please answer y or n.";
            });
            string low = v.ToLowerInvariant();
            return low == "y" || low == "yes" || low == "true";
        }

        public int Number(string key, string question, int def, int min, int max)
        {
            string v = Ask(key, question, def.ToString(), s =>
                int.TryParse(s, out int n) && n >= min && n <= max ? null : $"Please enter a whole number from {min} to {max}.");
            return int.Parse(v);
        }

        public string Choice(string key, string question, (string Value, string Label)[] options, string def)
        {
            if (TryAnswer(key, out string given) || _unattended)
            {
                string v0 = given ?? def;
                int idx = int.TryParse(v0, out int n0) && n0 >= 1 && n0 <= options.Length ? n0 - 1 : Array.FindIndex(options, o => string.Equals(o.Value, v0, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) throw new SetupAbort($"{key}: '{v0}' is not one of {string.Join(", ", Array.ConvertAll(options, o => o.Value))}.");
                Say($"{question} {options[idx].Label}");
                Log($"answer {key}: {options[idx].Value}");
                return options[idx].Value;
            }
            Say(question);
            for (int i = 0; i < options.Length; i++) Say($"  {i + 1}. {options[i].Label}");
            int defIndex = Math.Max(0, Array.FindIndex(options, o => string.Equals(o.Value, def, StringComparison.OrdinalIgnoreCase)));
            string v = Ask(key, "Choose", (defIndex + 1).ToString(), s =>
            {
                if (int.TryParse(s, out int n) && n >= 1 && n <= options.Length) return null;
                foreach (var o in options) if (string.Equals(o.Value, s, StringComparison.OrdinalIgnoreCase)) return null;
                return $"Please enter a number from 1 to {options.Length}.";
            });
            if (int.TryParse(v, out int pick)) return options[pick - 1].Value;
            foreach (var o in options) if (string.Equals(o.Value, v, StringComparison.OrdinalIgnoreCase)) return o.Value;
            return def;
        }

        // Typed without echo; an answers-file value is accepted for unattended installs but never written to the log.
        public string Secret(string key, string question)
        {
            if (TryAnswer(key, out string v)) { Log($"answer {key}: (set)"); return v; }
            if (_unattended) { Log($"answer {key}: (empty)"); return ""; }
            Console.Write(question + " (leave empty to skip): ");
            var sb = new StringBuilder();
            if (Console.IsInputRedirected)
            {
                sb.Append(ReadLine() ?? "");
            }
            else
            {
                while (true)
                {
                    ConsoleKeyInfo k = Console.ReadKey(intercept: true);
                    if (k.Key == ConsoleKey.Enter) break;
                    if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
                    if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
                }
            }
            Console.WriteLine();
            Log($"answer {key}: {(sb.Length > 0 ? "(set)" : "(empty)")}");
            return sb.ToString().Trim();
        }

        public void Dispose() { try { _log?.Dispose(); } catch { } _log = null; }
    }

    // A refusal the owner must read; the wizard stops without having changed anything further.
    internal sealed class SetupAbort : Exception
    {
        public SetupAbort(string message) : base(message) { }
    }

    // Test-only failure points named in KMH_SETUP_FAULT (comma-separated; "exit:<point>" ends the process there).
    internal static class SetupFault
    {
        public const string Variable = "KMH_SETUP_FAULT";
        private static readonly string[] Points = (System.Environment.GetEnvironmentVariable(Variable) ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        public static void At(string point)
        {
            if (Points.Length == 0) return;
            if (Array.IndexOf(Points, "exit:" + point) >= 0) System.Environment.Exit(99);
            if (Array.IndexOf(Points, point) >= 0) throw new IOException($"test fault at {point}");
        }
    }
}
