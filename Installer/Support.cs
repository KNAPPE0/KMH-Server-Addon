using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ColonyNexusSetup
{
    // The server's own rules (KmhRedact) for text that leaves the computer, plus the ids and e-mail addresses a log can carry.
    internal static class Redact
    {
        public const string Mask = "***REDACTED***", AddressMask = "[address]", PathMask = "[path]";

        private static readonly string[] SensitiveKeyParts =
        {
            "token", "secret", "password", "passwd", "apikey", "api_key", "authorization",
            "bearer", "webhook", "credential", "privatekey", "private_key", "clientsecret",
            "client_secret", "connectionstring", "connection_string", "auth",
        };

        private static readonly Regex LabelledSecret = new Regex(
            @"([A-Za-z0-9_-]*(?:" + string.Join("|", SensitiveKeyParts.Select(Regex.Escape)) + @")[A-Za-z0-9_-]*)""?\s*[:=]\s*[""']?([^\s""',}]{8,})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex Bearer = new Regex(@"(?i)\b(bearer|basic)\s+([A-Za-z0-9._~+/=-]{8,})", RegexOptions.CultureInvariant);
        private static readonly Regex BotToken = new Regex(@"\b[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{6,}\.[A-Za-z0-9_-]{20,}\b", RegexOptions.CultureInvariant);
        private static readonly Regex SignedUrl = new Regex(@"(?i)([?&]hm=)[A-Za-z0-9%._-]+", RegexOptions.CultureInvariant);
        private static readonly Regex Ipv4 = new Regex(@"(?<![\w.])(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)(?!\w)(?!\.\d)", RegexOptions.CultureInvariant);
        private static readonly Regex Ipv6Candidate = new Regex(@"(?<![\w:])(?:[0-9A-Fa-f]{0,4}:){2,7}(?:(?:\d{1,3}\.){3}\d{1,3}|[0-9A-Fa-f]{0,4})(?![\w:])", RegexOptions.CultureInvariant);
        private static readonly Regex WindowsFolders = new Regex(@"(?<![\w.])(?:[A-Za-z]:|\\\\[^\\/\s'""]+)[\\/](?:[^\\/:*?""<>|\r\n']+[\\/])+", RegexOptions.CultureInvariant);
        private static readonly Regex UnixFolders = new Regex(@"(?<![\w.:/~\\-])/(?:[^/\s'""<>|:]+/)+", RegexOptions.CultureInvariant);
        private static readonly Regex SteamId = new Regex(@"(?<!\d)7656119\d{10}(?!\d)", RegexOptions.CultureInvariant);
        private static readonly Regex LongId = new Regex(@"(?<![\w.])\d{15,22}(?![\w.])", RegexOptions.CultureInvariant);
        private static readonly Regex Email = new Regex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}", RegexOptions.CultureInvariant);

        public static string Secrets(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            string s = LabelledSecret.Replace(text, m => m.Groups[1].Value + "=" + Mask);
            s = Bearer.Replace(s, m => m.Groups[1].Value + " " + Mask);
            s = BotToken.Replace(s, Mask);
            return SignedUrl.Replace(s, m => m.Groups[1].Value + Mask);
        }

        // This computer's own loopback and "any" addresses say nothing about anyone, and help read a port problem.
        public static string Addresses(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            string s = Ipv4.Replace(text, m => m.Value == "127.0.0.1" || m.Value == "0.0.0.0" ? m.Value : AddressMask);
            return Ipv6Candidate.Replace(s, m =>
            {
                string v = m.Value;
                int colons = v.Count(c => c == ':');
                bool shaped = v.Contains("::") || colons == 7;
                if (v == "::1" || v == "::") return v;
                return shaped && System.Net.IPAddress.TryParse(v, out System.Net.IPAddress a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? AddressMask : v;
            });
        }

        public static string Paths(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            string s = WindowsFolders.Replace(text, m => PathMask + m.Value[m.Value.Length - 1]);
            return UnixFolders.Replace(s, m => PathMask + "/");
        }

        public static string Ids(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            string s = SteamId.Replace(text, "[steam id]");
            s = Email.Replace(s, "[e-mail]");
            return LongId.Replace(s, "[id]");
        }

        // Everything above, then the Windows account name wherever it is still spelled out.
        public static string Outward(string text)
        {
            string s = Ids(Paths(Addresses(Secrets(text))));
            string user = Environment.UserName;
            if (!string.IsNullOrEmpty(user) && user.Length >= 3) s = Regex.Replace(s, @"(?<![\w])" + Regex.Escape(user) + @"(?![\w])", "[user]", RegexOptions.IgnoreCase);
            return s;
        }
    }

    // A text file someone else can read to help: what setup sees of the computer and the server, logs only when asked.
    internal static class SupportReport
    {
        public const int LogLines = 200;

        public static string Build(ServerInfo s, bool withLog)
        {
            var b = new StringBuilder();
            b.AppendLine("Colony Nexus support report");
            b.AppendLine($"Made by Colony Nexus Server Setup {Release.Version} on {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC. Setup did not send it anywhere.");
            b.AppendLine("Passwords, tokens and keys, network addresses, Steam and Discord ids, e-mail addresses and folder names are removed.");
            b.AppendLine();
            b.AppendLine("Computer");
            b.AppendLine($"  Windows:            {Environment.OSVersion.Version} ({(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")})");
            b.AppendLine($"  .NET Framework:     {FrameworkRelease()}");
            b.AppendLine($"  Display scale:      {Ui.Factor:0.##}x, {(Theme.HighContrast ? "high contrast" : Theme.P.Dark ? "dark" : "light")} appearance");
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(s.Dir));
                b.AppendLine($"  Free on its drive:  {drive.AvailableFreeSpace / (1024L * 1024 * 1024)} GB");
            }
            catch { }
            b.AppendLine();
            b.AppendLine("Server");
            b.AppendLine($"  Colony Nexus:       {s.Version}{(s.IsOlderThanPackage ? $" (this setup installs {Release.Version})" : "")}");
            b.AppendLine($"  RimWorld:           {s.RimWorld}");
            b.AppendLine($"  State:              {s.StatusText()}");
            b.AppendLine($"  Game port:          {s.GamePort} ({(ServerInfo.PortListening(s.GamePort) ? "in use" : "free")})");
            b.AppendLine($"  Colony Nexus port:  {s.ApiPort} ({(ServerInfo.PortListening(s.ApiPort) ? "in use" : "free")})");
            b.AppendLine($"  This computer only: {(s.LocalOnly ? "yes" : "no")}");
            b.AppendLine($"  Public listing:     {(s.Public ? "on" : "off")}; telemetry {(s.Telemetry ? "on" : "off")}; Guild Federation {(s.Federation ? "on" : "off")}");
            b.AppendLine($"  Windows service:    {(s.ServiceName == null ? "none" : s.Service.ToString().ToLowerInvariant())}");
            if (s.UnfinishedMode != null) b.AppendLine($"  Unfinished setup:   {s.UnfinishedMode}");
            if (s.UpdateIncomplete) b.AppendLine("  Update:             did not finish (program files mixed)");
            List<string> backups = s.Backups();
            b.AppendLine($"  Setup backups:      {backups.Count}{(backups.Count > 0 ? ", newest " + File.GetLastWriteTimeUtc(Path.Combine(s.Dir, "KMH-Data-Backups", ".setup", backups[0])).ToString("yyyy-MM-dd HH:mm") + " UTC" : "")}");
            string setupLog = Newest(Path.Combine(s.Dir, "Logs"), "setup-*.log");
            if (setupLog != null) Tail(b, "Last setup run", setupLog, 80);
            if (withLog)
            {
                string serverLog = NewestServerLog(s.Dir);
                if (serverLog != null) Tail(b, "Server log", serverLog, LogLines);
                else { b.AppendLine(); b.AppendLine("Server log: none found in KMH-Data\\Debug or Logs."); }
            }
            return Redact.Outward(b.ToString());
        }

        private static void Tail(StringBuilder b, string title, string file, int lines)
        {
            b.AppendLine();
            b.AppendLine($"{title} ({Path.GetFileName(file)}, last {lines} lines)");
            try
            {
                string[] all;
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(fs, Encoding.UTF8)) all = r.ReadToEnd().Replace("\r\n", "\n").Split('\n');
                foreach (string l in all.Skip(Math.Max(0, all.Length - lines))) b.AppendLine("  " + l);
            }
            catch (Exception ex) { b.AppendLine("  (could not be read: " + ex.GetType().Name + ")"); }
        }

        private static string Newest(string dir, string pattern)
        {
            try { return Directory.Exists(dir) ? new DirectoryInfo(dir).GetFiles(pattern).OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.FullName).FirstOrDefault() : null; }
            catch { return null; }
        }

        // Colony Nexus writes its own log to KMH-Data\Debug; Logs holds only setup and service-host lines.
        private static string NewestServerLog(string dir)
        {
            try
            {
                string kmh = Newest(Path.Combine(dir, "KMH-Data", "Debug"), "KMH-*.log");
                if (kmh != null) return kmh;
                string logs = Path.Combine(dir, "Logs");
                if (!Directory.Exists(logs)) return null;
                return new DirectoryInfo(logs).GetFiles("*.*", SearchOption.TopDirectoryOnly)
                    .Where(f => (f.Extension == ".log" || f.Extension == ".txt") && !f.Name.StartsWith("setup-", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.FullName).FirstOrDefault();
            }
            catch { return null; }
        }

        private static string FrameworkRelease()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full"))
                    return k?.GetValue("Release") is int r ? $"4.x (release {r})" : "unknown";
            }
            catch { return "unknown"; }
        }
    }

    internal sealed class SupportForm : Form
    {
        private readonly ServerInfo _s;
        private readonly TextBox _preview = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = Ui.Mono, AccessibleName = "Report preview" };
        private readonly CheckBox _withLog = new CheckBox { Text = $"Include the last {SupportReport.LogLines} lines of the server log (it can name players; addresses, ids and secrets are removed)", AutoSize = true, MaximumSize = new Size(700, 0) };

        public SupportForm(ServerInfo s)
        {
            _s = s;
            Text = $"Support report - {s.DisplayName}";
            Ui.Begin(this);
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(780, 560);
            MinimumSize = new Size(560, 380);
            MinimizeBox = false;
            ShowInTaskbar = false;
            var intro = Theme.Muted(new Label
            {
                AutoSize = true, MaximumSize = new Size(740, 0), Margin = new Padding(0, 0, 0, 6),
                Text = "This is everything the report contains. Setup does not send it anywhere: save it or copy it, and share it only with someone you trust to help. " +
                       "Check it before you share it.",
            });
            var top = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(14, 12, 14, 6) };
            top.Controls.Add(intro);
            top.Controls.Add(_withLog);
            var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(14, 0, 14, 0) };
            body.Controls.Add(_preview);
            var save = new Button { Text = "Save as...", Width = 110, Height = 30 };
            var copy = new Button { Text = "Copy", Width = 90, Height = 30 };
            var close = new Button { Text = "Close", Width = 90, Height = 30, DialogResult = DialogResult.Cancel };
            Theme.Primary(save);
            var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(10) };
            bottom.Controls.AddRange(new Control[] { close, copy, save });
            Controls.Add(body);
            Controls.Add(top);
            Controls.Add(bottom);
            CancelButton = close;
            _withLog.CheckedChanged += (o, e) => Fill();
            save.Click += (o, e) => Save();
            copy.Click += (o, e) => { try { Clipboard.SetText(_preview.Text); } catch { } };
            Ui.End(this);
            Fill();
        }

        private void Fill()
        {
            Cursor = Cursors.WaitCursor;
            _preview.Text = SupportReport.Build(ServerInfo.Read(_s.Dir), _withLog.Checked).Replace("\n", Environment.NewLine).Replace("\r\r", "\r");
            Cursor = Cursors.Default;
        }

        private void Save()
        {
            using (var d = new SaveFileDialog
            {
                Title = "Save the support report",
                FileName = $"colony-nexus-support-{DateTime.Now:yyyyMMdd-HHmm}.txt",
                Filter = "Text file|*.txt",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                File.WriteAllText(d.FileName, _preview.Text, new UTF8Encoding(false));
            }
        }
    }
}
