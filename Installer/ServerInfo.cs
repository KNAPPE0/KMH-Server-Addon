using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Web.Script.Serialization;

namespace ColonyNexusSetup
{
    internal enum ServiceState { None, Stopped, Starting, Running, Stopping, Unknown }

    // One server folder as setup sees it: read from the files the wizard reads, never from a running server.
    internal sealed class ServerInfo
    {
        public const string AddonExe = "KMHServerAddon.exe";
        public const string StartCmd = "Start Colony Nexus Server.cmd";
        public const string SetupExeName = "Colony-Nexus-Server-Setup.exe";
        public const string ServiceMarker = ".colony-nexus-service.json";
        public const string Journal = ".colony-nexus-setup.json";
        public const string UpdateMarker = ".colony-nexus-setup-rollback.json";

        public string Dir;
        public bool Exists, HasProgram, HasServer;
        public string Name = "", Description = "", Version = "none", RimWorld = "1.7", Economy = "Balanced", Owner = "";
        public int GamePort = 25555, ApiPort = 5099, MaxPlayers = 100;
        public bool LocalOnly, Public, Telemetry, Federation, AllowAllMods, Discord, DiscordTokenSaved;
        public string DiscordGuild = "", DiscordChat = "", DiscordNews = "", DiscordAdmin = "";
        public string UnfinishedMode;
        public bool UpdateIncomplete, CanUndoUpdate;
        public string ServiceName;
        public ServiceState Service = ServiceState.None;
        public bool RunningHere, PortsBusy;

        public bool SetupCapable => VersionAtLeast(Version, 1, 4, 0);
        public bool IsOlderThanPackage => HasProgram && Compare(Version, Release.Version) < 0;
        public bool IsNewerThanPackage => HasProgram && Compare(Version, Release.Version) > 0;
        public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Path.GetFileName(Dir) : Name;

        public static string Normalize(string dir) => Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        public static ServerInfo Read(string dir)
        {
            var s = new ServerInfo { Dir = Normalize(dir) };
            s.Exists = Directory.Exists(s.Dir);
            if (!s.Exists) return s;
            s.HasProgram = File.Exists(Path.Combine(s.Dir, AddonExe));
            s.HasServer = s.HasProgram && (File.Exists(Path.Combine(s.Dir, "Configs", "ServerConfig.json")) || Directory.Exists(Path.Combine(s.Dir, "KMH-Data")));
            s.Version = s.HasProgram ? ProgramVersion(s.Dir) : "none";

            var cfg = Json.Read(Path.Combine(s.Dir, "Configs", "ServerConfig.json"));
            s.Name = Json.Str(cfg, "Name") ?? "";
            s.Description = Json.Str(cfg, "Description") ?? "";
            s.GamePort = Json.Int(cfg, "Port") ?? s.GamePort;
            s.MaxPlayers = Json.Int(cfg, "MaxPlayers") ?? s.MaxPlayers;
            s.Public = Json.Bool(cfg, "EnableServerBrowser") ?? false;
            s.Telemetry = Json.Bool(cfg, "EnableServerTelemetry") ?? false;
            s.AllowAllMods = Json.Bool(Json.Read(Path.Combine(s.Dir, "Configs", "ModConfig.json")), "AllowAllMods") ?? true;
            var transport = Json.Read(Kmh(s.Dir, "Transport"));
            s.ApiPort = Json.Int(transport, "KmhApiPort") ?? s.ApiPort;
            s.LocalOnly = Json.Str(cfg, "IP") == "127.0.0.1" && Json.Str(transport, "BindAddress") == "127.0.0.1";
            if (Json.Get(Json.Read(Kmh(s.Dir, "Staff")), "Owners") is System.Collections.ArrayList owners && owners.Count > 0) s.Owner = owners[0] as string ?? "";
            var global = Json.Read(Kmh(s.Dir, "Global"));
            var features = Json.Read(Kmh(s.Dir, "Features"));
            s.Federation = global != null && (Json.Bool(global, "BackendIdentity") ?? false) && (Json.Bool(features, "GuildFederation") ?? true);
            s.RimWorld = Json.Str(Json.Read(Kmh(s.Dir, "Mods")), "RimWorldVersion") ?? s.RimWorld;
            s.Economy = Json.Str(Json.Read(Kmh(s.Dir, "Economy")), "EconomyMode") ?? s.Economy;
            var discord = Json.Read(Path.Combine(s.Dir, "KMH-Data", "Config", "Discord", "DiscordConfig.json"));
            if (discord != null)
            {
                var bot = Json.Get(discord, "Bot") as Dictionary<string, object>;
                var ch = Json.Get(discord, "Channels") as Dictionary<string, object>;
                s.Discord = Json.Bool(discord, "Enabled") == true;
                s.DiscordTokenSaved = !string.IsNullOrEmpty(Json.Str(bot, "Token"));
                s.DiscordGuild = Json.Str(bot, "GuildId") ?? "";
                s.DiscordChat = Json.Str(ch, "Chat") ?? "";
                s.DiscordNews = Json.Str(ch, "Announcements") ?? "";
                s.DiscordAdmin = Json.Str(ch, "Admin") ?? "";
            }

            var journal = Json.Read(Path.Combine(s.Dir, Journal));
            string state = Json.Str(journal, "state") ?? "";
            var marker = Json.Read(Path.Combine(s.Dir, UpdateMarker));
            s.UpdateIncomplete = marker != null && Json.Bool(marker, "complete") == false;
            // For an update the marker decides: one finished or undone leaves the program whole, whatever the journal says.
            if (journal != null && !state.StartsWith("done", StringComparison.Ordinal) && (Json.Str(journal, "mode") != "update" || s.UpdateIncomplete))
                s.UnfinishedMode = Json.Str(journal, "mode");
            s.CanUndoUpdate = marker != null;

            s.ServiceName = Json.Str(Json.Read(Path.Combine(s.Dir, ServiceMarker)), "name");
            s.Service = ServiceStateOf(s.ServiceName);
            // The server process of a running service is the service, not a window (an administrator can see its path).
            s.RunningHere = !(s.Service == ServiceState.Starting || s.Service == ServiceState.Running || s.Service == ServiceState.Stopping) && ProcessRunsIn(s.Dir);
            s.PortsBusy = PortListening(s.GamePort) || PortListening(s.ApiPort);
            return s;
        }

        public string StatusText()
        {
            if (!Exists) return "folder missing";
            if (!HasProgram) return "no Colony Nexus program here";
            if (UpdateIncomplete) return "update did not finish";
            if (UnfinishedMode != null) return $"setup ({UnfinishedMode}) did not finish";
            if (!HasServer) return "not set up yet";
            switch (Service)
            {
                case ServiceState.Running: return "running (Windows service)";
                case ServiceState.Starting: return "starting (Windows service)";
                case ServiceState.Stopping: return "stopping (Windows service)";
                case ServiceState.Stopped: return RunningHere ? "running (window)" : "stopped (Windows service installed)";
            }
            if (RunningHere) return "running (window)";
            return PortsBusy ? "stopped - its ports are in use by another program" : "stopped";
        }

        public static string Kmh(string dir, string name) => Path.Combine(dir, "KMH-Data", "Config", name + ".json");

        // The wizard's own naming (systemd units on Linux): the name plus a short hash of the folder, so two servers never share one.
        public static string MakeServiceName(string name, string dir)
        {
            string s = new string((name ?? "").ToLowerInvariant().Select(ch => ch >= 'a' && ch <= 'z' || ch >= '0' && ch <= '9' ? ch : '-').ToArray()).Trim('-');
            while (s.Contains("--")) s = s.Replace("--", "-");
            if (s.Length == 0) s = "server";
            if (s.Length > 32) s = s.Substring(0, 32).Trim('-');
            using (var sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(dir));
                return $"colony-nexus-{s}-{h[0]:x2}{h[1]:x2}";
            }
        }

        public static string ProgramVersion(string dir)
        {
            string dll = Path.Combine(dir, "KMHServerAddon.dll");
            string exe = Path.Combine(dir, AddonExe);
            try
            {
                string v = File.Exists(dll) ? FileVersionInfo.GetVersionInfo(dll).ProductVersion : FileVersionInfo.GetVersionInfo(exe).ProductVersion;
                return string.IsNullOrWhiteSpace(v) || !char.IsDigit(v[0]) ? "unknown" : v.Trim();
            }
            catch { return "unknown"; }
        }

        public static bool VersionAtLeast(string v, int major, int minor, int patch) => Compare(v, $"{major}.{minor}.{patch}") >= 0;

        // Numeric parts before any "+build" suffix; "unknown" and "none" sort lowest.
        public static int Compare(string a, string b)
        {
            int[] pa = Parts(a), pb = Parts(b);
            for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                int x = i < pa.Length ? pa[i] : 0, y = i < pb.Length ? pb[i] : 0;
                if (x != y) return x.CompareTo(y);
            }
            return 0;
        }

        private static int[] Parts(string v)
        {
            if (string.IsNullOrEmpty(v) || !char.IsDigit(v[0])) return new[] { -1 };
            string core = v.Split('+', '-', ' ')[0];
            return core.Split('.').Select(p => int.TryParse(p, out int n) ? n : 0).ToArray();
        }

        public static ServiceState ServiceStateOf(string name)
        {
            if (string.IsNullOrEmpty(name)) return ServiceState.None;
            try
            {
                using (var sc = new ServiceController(name))
                {
                    switch (sc.Status)
                    {
                        case ServiceControllerStatus.Running: return ServiceState.Running;
                        case ServiceControllerStatus.Stopped: return ServiceState.Stopped;
                        case ServiceControllerStatus.StartPending: return ServiceState.Starting;
                        case ServiceControllerStatus.StopPending: return ServiceState.Stopping;
                        default: return ServiceState.Unknown;
                    }
                }
            }
            catch (InvalidOperationException) { return ServiceState.None; }
            catch { return ServiceState.Unknown; }
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

        public static string ImagePath(int pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
            }
            finally { CloseHandle(h); }
        }

        public static bool ProcessRunsIn(string dir)
        {
            string exe = Path.Combine(dir, AddonExe);
            foreach (Process p in Process.GetProcessesByName("KMHServerAddon"))
                using (p)
                    if (string.Equals(ImagePath(p.Id), exe, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // This computer's address on its home network, read from its own adapters; nothing is asked of any other computer.
        public static string LanAddress()
        {
            try
            {
                foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback || n.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    if (n.GetIPProperties().GatewayAddresses.Count == 0) continue;
                    foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
                    {
                        if (u.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                        byte[] b = u.Address.GetAddressBytes();
                        if (b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] >= 16 && b[1] <= 31) return u.Address.ToString();
                    }
                }
            }
            catch { }
            return null;
        }

        public static bool PortListening(int port)
        {
            try { return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port); }
            catch { return false; }
        }

        public List<string> Backups()
        {
            string d = Path.Combine(Dir, "KMH-Data-Backups", ".setup");
            if (!Directory.Exists(d)) return new List<string>();
            return Directory.GetFiles(d, "*.zip").OrderByDescending(File.GetLastWriteTimeUtc).Select(Path.GetFileName).ToList();
        }
    }

    internal static class Json
    {
        private static readonly JavaScriptSerializer S = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };

        public static Dictionary<string, object> Read(string path)
        {
            try { return File.Exists(path) ? S.Deserialize<Dictionary<string, object>>(File.ReadAllText(path)) : null; }
            catch { return null; }
        }

        public static object Get(Dictionary<string, object> d, string k) => d != null && d.TryGetValue(k, out object v) ? v : null;
        public static string Str(Dictionary<string, object> d, string k) => Get(d, k) is string s ? s : Get(d, k)?.ToString();
        public static int? Int(Dictionary<string, object> d, string k) => Get(d, k) is int i ? i : int.TryParse(Str(d, k), out int n) ? n : (int?)null;
        public static bool? Bool(Dictionary<string, object> d, string k) => Get(d, k) is bool b ? b : (bool?)null;
        public static string Write(object o) => S.Serialize(o);
    }
}
