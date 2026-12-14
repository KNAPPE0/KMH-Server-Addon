using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Setup
{
    // What the owner chose; written into RWT's and Colony Nexus's own files, never kept anywhere else.
    internal sealed class ServerChoices
    {
        public string Name = "My Colony Nexus Server", Description = "", RimWorld = "1.7", Economy = "Balanced";
        public bool ListPublicly, Telemetry, AllowAllMods = true, ApiLocalOnly;
        public int MaxPlayers = 100, GamePort = 25555, ApiPort = 5099;
        public string Password = "", DiscordToken = "", DiscordGuild = "", Owner = "";
        public string DiscordChat = "", DiscordNews = "", DiscordStaff = "";
        // Guild Federation contacts Colony Nexus Global, so a new server has it only after an explicit yes.
        public bool Discord, DiscordTokenSaved, GlobalIdentity;
        // The binds as the files held them (null for a new server), and whether the answer was "keep each as it is".
        public string GameBind, ApiBind;
        public bool KeepBinds;
        public bool BindsMixed => (GameBind == "127.0.0.1") != (ApiBind == "127.0.0.1");
    }

    internal static class SetupServer
    {
        public static bool Windows => OperatingSystem.IsWindows();
        public static string AddonExe => Windows ? "KMHServerAddon.exe" : "KMHServerAddon";

        // The server's world, players and both settings sets: setup backs them up and never deletes them. RWT's own
        // Backups folder is left out (it is already a set of copies, often six of the world).
        public static readonly string[] DataFolders = { "KMH-Data", "Assets", "Configs" };

        // Config file names as the server lays them out (KmhDataPaths); a server self-test keeps this list in step with it.
        public static readonly (string Name, string RelativePath, Func<object> Sample)[] KmhConfigs =
        {
            ("Economy",     "Config/Economy.json",                () => new Features.Economy.EconomyConfig()),
            ("Sites",       "Config/Sites.json",                  () => new Features.Sites.SitesConfig()),
            ("Frontier",    "Config/Frontier.json",               () => new Features.Frontier.FrontierConfig()),
            ("Discord",     "Config/Discord/DiscordConfig.json",  () => new Features.Discord.DiscordConfig()),
            ("Reputation",  "Config/Reputation.json",             () => new Features.Reputation.ReputationConfig()),
            ("Quests",      "Config/Quests.json",                 () => new Features.Quests.QuestsConfig()),
            ("Enforcement", "Config/Enforcement.json",            () => new Features.Enforcement.EnforcementConfig()),
            ("World",       "Config/World.json",                  () => new Features.World.WorldConfig()),
            ("Maintenance", "Config/Maintenance.json",            () => new Maintenance.MaintenanceConfig()),
            ("Transport",   "Config/Transport.json",              () => new Features.Transport.TransportConfig()),
            ("Features",    "Config/Features.json",               () => new Features.FeaturesConfig()),
            ("Chat",        "Config/Chat.json",                   () => new Features.Chat.ChatConfig()),
            ("Media",       "Config/Media.json",                  () => new Features.Media.MediaConfig()),
            ("Mail",        "Config/Mail.json",                   () => new Features.Mail.MailConfig()),
            ("Federation",  "Config/Federation.json",             () => new Features.Global.Federation.FederationConfig()),
            ("Mods",        "Config/Mods.json",                   () => new Features.Mods.ModPolicyConfig()),
            ("Staff",       "Config/Staff.json",                  () => new Features.Identity.StaffConfig()),
            ("Global",      "Config/Global.json",                 () => new Features.Global.GlobalConfig()),
        };

        public static string KmhConfigPath(string dir, string name)
        {
            var c = KmhConfigs.First(x => x.Name == name);
            return Path.Combine(dir, "KMH-Data", c.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        }

        public static string RwtConfig(string dir, string file) => Path.Combine(dir, "Configs", file);

        public static JObject ReadJson(string path)
        {
            if (!File.Exists(path)) return null;
            return JObject.Parse(File.ReadAllText(path));
        }

        // Write-then-rename so a crash never leaves half a file; the previous file is kept once as <name>.setup-backup,
        // and on Linux the new file keeps the old one's permissions (a 0600 token file stays 0600).
        public static void WriteAtomic(string path, Action<string> write, bool keepBackup = false)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + ".setup-tmp";
            write(tmp);
            if (File.Exists(path))
            {
                string bak = path + ".setup-backup";
                if (keepBackup && !File.Exists(bak)) File.Copy(path, bak);
                if (!Windows) File.SetUnixFileMode(tmp, File.GetUnixFileMode(path));
            }
            SetupFault.At("replace:" + Path.GetFileName(path));
            File.Move(tmp, path, overwrite: true);
        }

        public static void WriteJson(string path, JObject o, bool keepBackup = true) =>
            WriteAtomic(path, t => File.WriteAllText(t, JsonConvert.SerializeObject(o, Formatting.Indented), new UTF8Encoding(false)), keepBackup);

        // RWT reads these at its first start; written first so a new server never starts listed or sending telemetry by accident.
        public static void WriteRwtConfigs(string dir, ServerChoices c, SetupIo io, bool fresh)
        {
            string sc = RwtConfig(dir, "ServerConfig.json");
            JObject s = ReadJson(sc) ?? new JObject
            {
                ["Name"] = "", ["Description"] = "", ["DiscordURL"] = "", ["SteamWorkshopURL"] = "", ["ServerImageURL"] = "",
                ["IP"] = "0.0.0.0", ["Port"] = 25555, ["MaxPlayers"] = 100, ["Verbosity"] = 0, ["DisplayChatInConsole"] = false,
                ["UseUPnP"] = false, ["UseClientSave"] = true, ["EnableServerBrowser"] = false, ["EnableServerTelemetry"] = false,
            };
            s["Name"] = c.Name;
            s["Description"] = c.Description ?? "";
            s["Port"] = c.GamePort;
            s["MaxPlayers"] = c.MaxPlayers;
            s["EnableServerBrowser"] = c.ListPublicly;
            s["EnableServerTelemetry"] = c.Telemetry;
            s["IP"] = Bind(c, (string)s["IP"]);
            // A new server never opens router ports by itself; an owner who turned UPnP on later keeps it.
            if (fresh) s["UseUPnP"] = false;
            else if ((bool?)s["UseUPnP"] == true) io.Info("UPnP is on in Configs/ServerConfig.json: RimWorld Together asks the router to open its game port. Setup leaves it as you set it.");
            WriteJson(sc, s);
            io.Ok("RimWorld Together settings written (Configs/ServerConfig.json)");

            string mc = RwtConfig(dir, "ModConfig.json");
            JObject m = ReadJson(mc) ?? new JObject { ["AllowAllMods"] = false, ["EnforceSettings"] = false, ["ModOrder"] = null, ["ModConfigs"] = new JArray() };
            m["AllowAllMods"] = c.AllowAllMods;
            WriteJson(mc, m);

            string pc = RwtConfig(dir, "PasswordConfig.json");
            if (!string.IsNullOrEmpty(c.Password) || File.Exists(pc))
            {
                JObject p = ReadJson(pc) ?? new JObject { ["Password"] = "" };
                if (!string.IsNullOrEmpty(c.Password)) p["Password"] = c.Password;
                WriteJson(pc, p, keepBackup: false);
                if (!Windows) File.SetUnixFileMode(pc, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                io.Ok(string.IsNullOrEmpty(c.Password) ? "server password unchanged" : "server password set (Configs/PasswordConfig.json)");
            }
        }

        // An RWT server that never started has no ServerConfig.json yet; its own first one would be listed publicly.
        public static void EnsureRwtConfig(string dir, SetupIo io)
        {
            if (File.Exists(RwtConfig(dir, "ServerConfig.json"))) return;
            io.Info("RimWorld Together has not written its settings yet. Setup writes them now so its first start is not listed in its public browser and sends no telemetry ('setup configure' changes them).");
            WriteRwtConfigs(dir, SetupChecks.ReadChoices(dir), io, fresh: true);
        }

        // 127.0.0.1 when local-only; a local-only port opened up goes back to all interfaces; any other bind is the owner's.
        private static string LocalBind(bool localOnly, string current) =>
            localOnly ? "127.0.0.1" : string.IsNullOrEmpty(current) || current == "127.0.0.1" ? "0.0.0.0" : current;

        // The one answer applies to both ports; only "keep" (offered when the two differ) leaves each as it was.
        private static string Bind(ServerChoices c, string current) =>
            c.KeepBinds ? (string.IsNullOrEmpty(current) ? "0.0.0.0" : current) : LocalBind(c.ApiLocalOnly, current);

        public static string DescribeBind(string bind) => bind switch
        {
            "127.0.0.1" => "127.0.0.1 (this computer only)",
            null or "" => "0.0.0.0 (all networks, the default)",
            "0.0.0.0" => "0.0.0.0 (all networks)",
            _ => $"{bind} (that address only)",
        };

        // Transport.json can be setup's own pre-start file; these only the server's first start writes.
        private static readonly string[] ServerWritten = { "Staff", "Mods", "Economy", "Discord" };
        public static bool KmhGenerated(string dir) => ServerWritten.Any(n => File.Exists(KmhConfigPath(dir, n)));
        public static List<string> KmhMissing(string dir) => ServerWritten.Where(n => !File.Exists(KmhConfigPath(dir, n))).ToList();

        // Before the first start: it would otherwise register with Global and bind the Colony Nexus API on 0.0.0.0:5099
        // whatever the owner answered. A partial file is safe there; the server still treats the install as new.
        public static void WritePreStart(string dir, ServerChoices c, SetupIo io)
        {
            string transport = KmhConfigPath(dir, "Transport");
            JObject t = ReadJson(transport) ?? new JObject();
            t["KmhApiPort"] = c.ApiPort;
            t["BindAddress"] = Bind(c, (string)t["BindAddress"]);
            WriteJson(transport, t, keepBackup: false);
            WriteGlobalConsent(dir, c, io);
        }

        public static void WriteGlobalConsent(string dir, ServerChoices c, SetupIo io)
        {
            // Written either way, so the next run reads the owner's answer back instead of the server's default.
            foreach (var (name, key) in new[] { ("Global", "BackendIdentity"), ("Features", "GuildFederation") })
            {
                string path = KmhConfigPath(dir, name);
                JObject o = ReadJson(path) ?? new JObject();
                o[key] = c.GlobalIdentity;
                WriteJson(path, o, keepBackup: false);
            }
            bool listed = (bool?)ReadJson(KmhConfigPath(dir, "Global"))?["Enabled"] == true;
            if (c.GlobalIdentity) io.Ok("Registered privately: this server registers an unlisted identity with Colony Nexus Global at its first start, so players can sign in");
            else if (listed) io.Ok("Private identity and Guild Federation off. The server is still listed on Colony Nexus Global ('kmh global setup'), so players can sign in; 'kmh global disable' in the console stops that.");
            else io.Warn("Not registered: players cannot sign in, so nobody can join. 'kmh global private' in the console registers the server later");
        }

        // After the first start generated every Colony Nexus file, only the values the owner chose are changed.
        public static void ApplyKmhChoices(string dir, ServerChoices c, SetupIo io)
        {
            if (!string.IsNullOrWhiteSpace(c.Owner))
                Edit(dir, "Staff", o =>
                {
                    if (o["Owners"] is not JArray owners) o["Owners"] = owners = new JArray();
                    if (!owners.Any(t => string.Equals((string)t, c.Owner, StringComparison.OrdinalIgnoreCase))) owners.Add(c.Owner);
                });
            Edit(dir, "Transport", o => { o["KmhApiPort"] = c.ApiPort; o["BindAddress"] = Bind(c, (string)o["BindAddress"]); });
            Edit(dir, "Mods", o => o["RimWorldVersion"] = c.RimWorld);
            Edit(dir, "Economy", o => o["EconomyMode"] = c.Economy);
            Edit(dir, "Discord", o =>
            {
                o["Enabled"] = c.Discord;
                if (!c.Discord) return;
                if (o["Channels"] is not JObject ch) o["Channels"] = ch = new JObject();
                string oldNews = (string)ch["Announcements"] ?? "";
                ch["Chat"] = c.DiscordChat; ch["Announcements"] = c.DiscordNews; ch["Admin"] = c.DiscordStaff;
                // Leaderboards, the marketplace and site events follow the announcements channel unless set apart by hand.
                foreach (string k in new[] { "Leaderboard", "Marketplace", "SiteEvents" })
                    if (string.IsNullOrEmpty((string)ch[k]) || (string)ch[k] == oldNews) ch[k] = c.DiscordNews;
                if (string.IsNullOrEmpty(c.DiscordToken) && string.IsNullOrEmpty(c.DiscordGuild)) return;
                if (o["Bot"] is not JObject bot) o["Bot"] = bot = new JObject();
                if (!string.IsNullOrEmpty(c.DiscordToken)) bot["Token"] = c.DiscordToken;
                if (!string.IsNullOrEmpty(c.DiscordGuild)) bot["GuildId"] = c.DiscordGuild;
            }, keepBackup: false);
            if (!Windows) File.SetUnixFileMode(KmhConfigPath(dir, "Discord"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            io.Ok("Colony Nexus settings applied (KMH-Data/Config)");
        }

        // Without the tools a "Play here" button only fails, so playback follows whether they are installed.
        public static void SetVideoPlayback(string dir, bool on, SetupIo io)
        {
            if (!File.Exists(KmhConfigPath(dir, "Media"))) return;
            // Never written off: the server already stands down without the tools, and an "off" left here outlived a later install.
            if (!on) { io.Info("video playback starts on its own once the media tools are installed ('KMHServerAddon setup check' offers them)"); return; }
            Edit(dir, "Media", o =>
            {
                if (o["Video"] is JObject v) v["ServerEnabled"] = on;
                if (o["Watch"] is JObject w) w["PagePlayback"] = on;
            });
            if (on) io.Ok("video playback is on (media tools found)");
            else io.Info("video playback is off until the media tools are installed ('KMHServerAddon setup check' offers them)");
        }

        private static void Edit(string dir, string name, Action<JObject> change, bool keepBackup = true)
        {
            string path = KmhConfigPath(dir, name);
            JObject o = ReadJson(path) ?? throw new SetupAbort($"{name} settings were not generated ({path}). Run setup again; it repeats the first start.");
            change(o);
            WriteJson(path, o, keepBackup);
        }

        // A load test through the real setting classes: the same check the server runs at boot.
        public static List<string> ValidateKmhConfigs(string dir, out List<string> syntaxOnly)
        {
            var bad = new List<string>();
            syntaxOnly = new List<string>();
            foreach (var cfg in KmhConfigs)
            {
                string path = Path.Combine(dir, "KMH-Data", cfg.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path)) continue;
                string json;
                try { json = File.ReadAllText(path); } catch (Exception ex) { bad.Add($"{cfg.Name}: unreadable ({ex.GetType().Name})"); continue; }
                if (!LoadTest(cfg.Sample, json, out string err, out bool shallow)) bad.Add($"{cfg.Name}: {err}");
                else if (shallow) syntaxOnly.Add(cfg.Name);
            }
            return bad;
        }

        // A few setting classes reach RimWorld Together types that only exist inside a running server; those get a JSON check.
        public static bool LoadTest(Func<object> sample, string json, out string error, out bool syntaxOnly)
        {
            syntaxOnly = false;
            object s = null;
            try { s = sample(); } catch (Exception ex) when (NeedsRwt(ex)) { }
            if (s != null)
            {
                try { return Maintenance.KmhConfigValidation.LoadTest(json, s, out error); }
                catch (Exception ex) when (NeedsRwt(ex)) { }
            }
            syntaxOnly = true;
            try { JToken.Parse(json); error = null; return true; }
            catch (JsonReaderException ex) { error = $"invalid JSON at line {ex.LineNumber}, position {ex.LinePosition}"; return false; }
        }

        public static bool NeedsRwt(Exception ex) =>
            ex is FileNotFoundException || ex is FileLoadException || ex is TypeLoadException || ex is MissingMethodException
            || (ex is TypeInitializationException t && t.InnerException != null && NeedsRwt(t.InnerException));

        public static List<string> ValidateRwtConfigs(string dir)
        {
            var bad = new List<string>();
            string cfgDir = Path.Combine(dir, "Configs");
            if (!Directory.Exists(cfgDir)) return bad;
            foreach (string f in Directory.GetFiles(cfgDir, "*.json", SearchOption.AllDirectories))
            {
                try { JToken.Parse(File.ReadAllText(f)); }
                catch (JsonReaderException ex) { bad.Add($"{Path.GetRelativePath(dir, f)}: invalid JSON at line {ex.LineNumber}, position {ex.LinePosition}"); }
                catch (Exception ex) { bad.Add($"{Path.GetRelativePath(dir, f)}: unreadable ({ex.GetType().Name})"); }
            }
            return bad;
        }

        // Read from the system's listener table: binding to test would trip the Windows firewall prompt and miss loopback-only listeners.
        public static bool PortFree(int port) =>
            !System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port);

        public static int NextFreePort(int from)
        {
            for (int p = from; p < from + 200 && p <= 65535; p++) if (PortFree(p)) return p;
            return -1;
        }

        // Processes started from this folder: the server must be stopped before files it holds are replaced.
        public static List<Process> RunningServers(string dir)
        {
            var found = new List<Process>();
            string exe = Path.GetFullPath(Path.Combine(dir, AddonExe));
            int self = Environment.ProcessId;
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id == self) continue;
                    if (!p.ProcessName.StartsWith("KMHServerAddon", StringComparison.OrdinalIgnoreCase) && !p.ProcessName.StartsWith("RTServer", StringComparison.OrdinalIgnoreCase)) continue;
                    string path = p.MainModule?.FileName;
                    if (path != null && string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetDirectoryName(exe),
                                                      Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) found.Add(p);
                }
                catch { }
            }
            return found;
        }

        // A server started another way (a renamed exe, 'dotnet KMHServerAddon.dll', another account, a linked folder) is
        // missed by the process check, but it still holds this server's ports. --force overrides a port another program uses.
        public static void RefuseIfRunning(string dir, Dictionary<string, string> opts, string action)
        {
            if (RunningServers(dir).Count > 0) throw new SetupAbort($"The server in this folder is running. Stop it before you {action}.");
            if (opts != null && opts.ContainsKey("force") || !File.Exists(RwtConfig(dir, "ServerConfig.json"))) return;
            // No world, and either never through a start or a new-server run that has not finished: nothing to damage,
            // and a first start that failed beside a busy port must be retryable with other ports.
            JObject j = SetupMain.ReadJournal(dir);
            bool unfinishedNew = j != null && (string)j["mode"] == "new" && !((string)j["state"] ?? "").StartsWith("done", StringComparison.Ordinal);
            if ((!KmhGenerated(dir) || unfinishedNew) && !SetupChecks.HasPlayerData(dir)) return;
            ServerChoices c = SetupChecks.ReadChoices(dir);
            // Without Transport.json the API port is only the default, which another server here may rightly hold.
            var ports = File.Exists(KmhConfigPath(dir, "Transport")) ? new[] { c.GamePort, c.ApiPort } : new[] { c.GamePort };
            var busy = ports.Distinct().Where(p => !PortFree(p)).ToList();
            if (busy.Count > 0)
                throw new SetupAbort($"Port {string.Join(" and ", busy)} of this server is in use, so it may be running (started another way). " +
                                     $"Stop it before you {action}. If another program uses the port, run setup again with --force.");
        }

        public static bool MayBeRunning(string dir, Dictionary<string, string> opts)
        {
            try { RefuseIfRunning(dir, opts, ""); return false; }
            catch (SetupAbort) { return true; }
        }

        internal sealed class BootResult
        {
            public bool Ready, Listening, NotOperational, TimedOut;
            public int ListeningPort;
            public string LogFile, Problem;
        }

        // The server's own first start writes every default; setup waits for "ready", then stops it the normal way.
        public static BootResult FirstBoot(string dir, SetupIo io, int timeoutSeconds = 180)
        {
            var r = new BootResult();
            string logs = Path.Combine(dir, "Logs");
            Directory.CreateDirectory(logs);
            r.LogFile = Path.Combine(logs, $"setup-first-start-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log");
            string self = Environment.ProcessPath ?? Path.Combine(dir, AddonExe);
            bool viaDotnet = Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
            var psi = new ProcessStartInfo(viaDotnet ? self : Path.Combine(dir, AddonExe))
            {
                WorkingDirectory = dir, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            };
            if (viaDotnet) psi.ArgumentList.Add(Path.Combine(dir, "KMHServerAddon.dll"));
            psi.Environment.Remove("KMH_REEXEC");
            psi.Environment.Remove(SetupFault.Variable);
            using var log = new StreamWriter(r.LogFile, append: false, new UTF8Encoding(false)) { AutoFlush = true };
            var done = new ManualResetEventSlim();
            object gate = new object();
            void OnLine(string line)
            {
                if (line == null) return;
                lock (gate)
                {
                    log.WriteLine(line);
                    if (line.Contains("Colony Nexus is ready")) r.Ready = true;
                    if (line.Contains("NOT operational")) { r.NotOperational = true; r.Problem = line.Trim(); }
                    int at = line.IndexOf("Listening for users at ", StringComparison.Ordinal);
                    if (at >= 0)
                    {
                        r.Listening = true;
                        string tail = line.Substring(at + "Listening for users at ".Length).Trim();
                        int colon = tail.LastIndexOf(':');
                        if (colon > 0 && int.TryParse(tail.Substring(colon + 1), out int port)) r.ListeningPort = port;
                    }
                    if ((r.Ready && r.Listening) || r.NotOperational) done.Set();
                }
            }
            io.Say("  Starting the server once so it can create its files (this takes up to a minute)...");
            using Process p = Process.Start(psi) ?? throw new SetupAbort("The server could not be started.");
            p.OutputDataReceived += (_, e) => OnLine(e.Data);
            p.ErrorDataReceived += (_, e) => OnLine(e.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            var start = DateTime.UtcNow;
            while (!done.Wait(500))
            {
                if (p.HasExited) break;
                if ((DateTime.UtcNow - start).TotalSeconds > timeoutSeconds) { r.TimedOut = true; break; }
            }
            Thread.Sleep(3000);
            StopStarted(p, dir);
            if (!r.Ready && !r.NotOperational && r.Problem == null)
                r.Problem = r.TimedOut ? $"the server did not report ready within {timeoutSeconds} s" : "the server stopped before it was ready";
            return r;
        }

        // Stopping the process setup started is the normal stop: the server notices, saves, and exits.
        private static void StopStarted(Process p, string dir)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: false); } catch { }
            DateTime until = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < until && RunningServers(dir).Count > 0) Thread.Sleep(500);
            foreach (Process left in RunningServers(dir)) { try { left.Kill(entireProcessTree: true); } catch { } }
        }

        // True when a systemd unit was written (Linux, and a folder path a unit can hold).
        public static bool WriteStartFiles(string dir, ServerChoices c, SetupIo io)
        {
            if (Windows)
            {
                string cmd = Path.Combine(dir, "Start Colony Nexus Server.cmd");
                File.WriteAllText(cmd,
                    "@echo off\r\n" +
                    "rem Starts this Colony Nexus server in this window. To stop it, press Ctrl+C here (it saves first).\r\n" +
                    "cd /d \"%~dp0\"\r\n" +
                    "\"%~dp0KMHServerAddon.exe\"\r\n" +
                    "pause\r\n", new UTF8Encoding(false));
                io.Ok($"created \"{Path.GetFileName(cmd)}\" (double-click it to start the server)");
                return false;
            }
            string start = Path.Combine(dir, "start-server.sh");
            File.WriteAllText(start,
                "#!/bin/sh\n" +
                "# Starts this Colony Nexus server in the terminal. Ctrl+C stops it (it saves first).\n" +
                "cd \"$(dirname \"$0\")\" && exec ./KMHServerAddon\n", new UTF8Encoding(false));
            SetupRwt.MakeExecutable(start);
            io.Ok("created start-server.sh");
            // The folder goes into a shell line and a systemd unit: characters either would interpret get no unit at all.
            if (dir.Any(ch => ch is '\'' or '"' or '$' or '`' or '\\' or '%' || char.IsControl(ch)))
            {
                io.Info("No systemd unit written: the folder path contains a quote, $, `, \\ or % that a unit file cannot hold safely.");
                io.Info("start-server.sh works as is; for a service, move the folder to a plain path such as /srv/colony-nexus first.");
                return false;
            }
            string unitName = ServiceName(c.Name, dir);
            string unit = Path.Combine(dir, unitName + ".service");
            File.WriteAllText(unit, ServiceUnit(dir, unitName, c.Name, Environment.UserName), new UTF8Encoding(false));
            string console = Path.Combine(dir, "server-console.sh");
            File.WriteAllText(console,
                "#!/bin/sh\n" +
                $"# Types one command into the running {unitName} service's console, e.g.: ./server-console.sh kmh status\n" +
                $"[ -p /run/{unitName}/console ] || {{ echo \"{unitName} is not running as a service\"; exit 1; }}\n" +
                $"printf '%s\\n' \"$*\" > /run/{unitName}/console\n", new UTF8Encoding(false));
            SetupRwt.MakeExecutable(console);
            io.Ok($"created {unitName}.service and server-console.sh (optional: run the server as a system service)");
            return true;
        }

        // ASCII only (systemd), and a short hash of the folder so two servers with the same name get separate units.
        public static string ServiceName(string name, string dir)
        {
            string s = new string((name ?? "").ToLowerInvariant().Select(ch => ch is >= 'a' and <= 'z' or >= '0' and <= '9' ? ch : '-').ToArray()).Trim('-');
            while (s.Contains("--")) s = s.Replace("--", "-");
            if (s.Length == 0) s = "server";
            if (s.Length > 32) s = s.Substring(0, 32).Trim('-');
            string tag = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(dir))).Substring(0, 4).ToLowerInvariant();
            return $"colony-nexus-{s}-{tag}";
        }

        // The layout production servers run with: a console FIFO, SIGINT (the add-on saves on it), restart on failure.
        public static string ServiceUnit(string dir, string unitName, string serverName, string user) =>
            "[Unit]\n" +
            $"Description=Colony Nexus server {new string(serverName.Where(ch => !char.IsControl(ch)).ToArray()).Replace("%", "%%")} (RimWorld Together + Colony Nexus)\n" +
            "After=network-online.target\nWants=network-online.target\nStartLimitBurst=5\nStartLimitIntervalSec=300\n\n" +
            "[Service]\nType=simple\n" +
            $"User={user}\n" +
            $"WorkingDirectory={dir}\n" +
            $"RuntimeDirectory={unitName}\nRuntimeDirectoryMode=0700\n" +
            $"ExecStartPre=/bin/sh -c 'rm -f /run/{unitName}/console; mkfifo -m 0600 /run/{unitName}/console'\n" +
            $"ExecStart=/bin/sh -c 'exec 3<>/run/{unitName}/console; exec \"{dir}/KMHServerAddon\" <&3'\n" +
            // 42 is 'kmh restart' (KmhRestart.ExitCode): a clean exit that must still be started again.
            "KillSignal=SIGINT\nTimeoutStopSec=90\nRestart=on-failure\nRestartSec=15\nSuccessExitStatus=42\nRestartForceExitStatus=42\n" +
            "StandardOutput=journal\nStandardError=journal\nNoNewPrivileges=true\n\n" +
            "[Install]\nWantedBy=multi-user.target\n";
    }
}
