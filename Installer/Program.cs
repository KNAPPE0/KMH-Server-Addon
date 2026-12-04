using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ColonyNexusSetup
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] argv)
        {
            Utf8ChildInput();
            Args a = Args.Parse(argv);
            if (a.Has("service-host")) return ServiceHost.RunAsService(a.Get("dir"), a.Get("name"), a.Get("owner-sid"));
            CleanTemp();
            if (a.Has("service-test") || a.Has("admin") || a.Has("console") || a.Has("cli") || a.Has("screenshot") || a.Has("help"))
            {
                Out.Begin(a.Get("out"));
                try
                {
                    if (a.Has("service-test")) return ServiceHost.RunInConsole(a.Get("dir"), a.Get("stop-file"));
                    if (a.Has("admin")) return AdminActions.Run(a);
                    if (a.Has("console")) return ConsoleClient.Run(a.Get("dir"), a.Get("console"));
                    if (a.Has("screenshot")) return Screens.Render(a);
                    if (a.Has("help")) { Cli.Help(); return 0; }
                    return Cli.Run(a);
                }
                catch (PackageProblem ex) { Out.Line($"[fail] {ex.Headline} {ex.Message}"); Out.Line($"[setup] package problem: {ex.Kind}"); return 1; }
                catch (Exception ex) { Out.Line("[fail] " + ex.Message); return 1; }
                finally { Out.End(); }
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string dir = a.Get("dir");
            while (true)
            {
                Theme.Refresh();
                var main = new MainForm(dir);
                Application.Run(main);
                if (!main.RestartRequested) break;
                dir = main.FocusDir;
            }
            return 0;
        }

        // A run that was ended (power cut, task killed) leaves its package copy and answers file, which may hold a password.
        private static void CleanTemp()
        {
            try
            {
                var temp = new System.IO.DirectoryInfo(System.IO.Path.GetTempPath());
                DateTime cutoff = DateTime.UtcNow.AddHours(-2);
                foreach (var d in temp.GetDirectories("colony-nexus-setup-*"))
                    if (d.LastWriteTimeUtc < cutoff) try { d.Delete(true); } catch { }
                foreach (var f in temp.GetFiles("colony-nexus-answers-*.json"))
                    if (f.LastWriteTimeUtc < cutoff) try { f.Delete(); } catch { }
                foreach (var f in temp.GetFiles("colony-nexus-admin-*.txt"))
                    if (f.LastWriteTimeUtc < cutoff) try { f.Delete(); } catch { }
            }
            catch { }
        }

        // Process.StandardInput takes Console.InputEncoding: a UTF-8 console adds a byte-order mark to the first command,
        // and no console (a service) falls back to the ANSI code page. The server reads UTF-8, so pin that, without the mark.
        private static void Utf8ChildInput()
        {
            try { typeof(Console).GetField("_inputEncoding", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, new System.Text.UTF8Encoding(false)); }
            catch { }
        }
    }

    // "--key value" pairs and "--flag" switches; a value never starts with "--".
    internal sealed class Args
    {
        private readonly Dictionary<string, string> _v = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static Args Parse(string[] argv)
        {
            var a = new Args();
            for (int i = 0; i < argv.Length; i++)
            {
                if (!argv[i].StartsWith("--", StringComparison.Ordinal)) continue;
                string k = argv[i].Substring(2);
                bool hasValue = i + 1 < argv.Length && !argv[i + 1].StartsWith("--", StringComparison.Ordinal);
                a._v[k] = hasValue ? argv[++i] : "true";
            }
            return a;
        }

        public bool Has(string k) => _v.ContainsKey(k);
        public string Get(string k) => _v.TryGetValue(k, out string v) ? v : null;
        public bool Flag(string k) => _v.TryGetValue(k, out string v) && v != "false";
    }

    // What this build installs, pinned by the release build; an unpinned build only takes a package with its checksum.
    internal static class Release
    {
        public static readonly string Version = Meta("CnVersion") ?? "1.4.0";
        // A test run (KMH_SELFTEST=1) may point the download at a local server; the pinned checksum still decides.
        public static readonly string PackageUrl = (Environment.GetEnvironmentVariable("KMH_SELFTEST") == "1" ? Environment.GetEnvironmentVariable("CN_SETUP_PACKAGE_URL") : null) ?? Meta("CnPackageUrl");
        public static readonly string PackageSha256 = Meta("CnPackageSha256")?.ToLowerInvariant();
        public static string PackageName => $"KMH-ColonyNexus-ServerAddon-v{Version}-win-x64-selfcontained.zip";
        public static bool Pinned => PackageSha256 != null && PackageSha256.Length == 64 && PackageSha256.All(Uri.IsHexDigit);

        private static string Meta(string key)
        {
            string v = typeof(Release).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(m => m.Key == key)?.Value;
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }
    }

    // Command-line modes write here: the parent console when there is one, and the --out file.
    internal static class Out
    {
        private static System.IO.StreamWriter _file;
        private static bool _console;

        [DllImport("kernel32.dll")] private static extern bool AttachConsole(int pid);

        public static void Begin(string path)
        {
            _console = AttachConsole(-1);
            if (_console) Console.WriteLine();
            if (string.IsNullOrEmpty(path)) return;
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)));
            _file = new System.IO.StreamWriter(path, false, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
        }

        public static void Line(string s)
        {
            lock (typeof(Out))
            {
                if (_console) Console.WriteLine(s);
                _file?.WriteLine(s);
            }
        }

        public static void End() { try { _file?.Dispose(); } catch { } _file = null; }
    }
}
