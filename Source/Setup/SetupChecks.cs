using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Setup
{
    internal static class SetupChecks
    {
        // The installers this package ships; setup runs one only if it still matches, so an edited copy is never executed.
        private static readonly Dictionary<string, string> MediaInstallerSha256 = new Dictionary<string, string>
        {
            ["get-media-tools.ps1"] = "88caade4f426e0dc237723c9d18cf53476abd8e11e6b161e55d72f7080c3a037",
            ["get-media-tools.sh"] = "b5f310eaff3fa4498f7796be6677bb6f62dd97c4dddb45c350fe52cd1ce848fe",
        };

        // YouTube changes often and an old yt-dlp stops fetching from it; the Docker image refreshes at the same age.
        internal const int YtDlpMaxDays = 14;

        internal static int YtDlpAgeDays(string dir)
        {
            string f = Path.Combine(dir, "Tools", "yt-dlp" + (SetupServer.Windows ? ".exe" : ""));
            return File.Exists(f) ? (int)(DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalDays : -1;
        }

        public static bool HasServer(string dir) =>
            File.Exists(Path.Combine(dir, SetupRwt.ServerExeName(SetupServer.Windows))) || Directory.Exists(Path.Combine(dir, "KMH-Data", "Config"))
            || File.Exists(Path.Combine(dir, "Configs", "ServerConfig.json"));

        // A generated world or any player means real data (a fresh first start makes neither): setup then never creates over it.
        public static bool HasPlayerData(string dir)
        {
            bool any(string sub) { string d = Path.Combine(dir, "Assets", sub); return Directory.Exists(d) && Directory.EnumerateFileSystemEntries(d).Any(); }
            return any("Users") || any("Saves") || any("Maps") || any("Settlements") || File.Exists(Path.Combine(dir, "Assets", "WorldValuesFile.json"));
        }

        public static bool MediaToolsPresent(string dir)
        {
            string tools = Path.Combine(dir, "Tools");
            string ext = SetupServer.Windows ? ".exe" : "";
            return File.Exists(Path.Combine(tools, "yt-dlp" + ext)) && File.Exists(Path.Combine(tools, "ffmpeg" + ext))
                && File.Exists(Path.Combine(tools, "ffprobe" + ext));
        }

        // The values setup asks about, as the server's own files currently hold them.
        public static ServerChoices ReadChoices(string dir)
        {
            var c = new ServerChoices();
            JObject s = SafeRead(SetupServer.RwtConfig(dir, "ServerConfig.json"));
            if (s != null)
            {
                c.Name = (string)s["Name"] ?? c.Name;
                c.Description = (string)s["Description"] ?? "";
                c.GamePort = (int?)s["Port"] ?? c.GamePort;
                c.MaxPlayers = (int?)s["MaxPlayers"] ?? c.MaxPlayers;
                c.ListPublicly = (bool?)s["EnableServerBrowser"] ?? false;
                c.Telemetry = (bool?)s["EnableServerTelemetry"] ?? false;
            }
            JObject m = SafeRead(SetupServer.RwtConfig(dir, "ModConfig.json"));
            if (m != null) c.AllowAllMods = (bool?)m["AllowAllMods"] ?? false;
            JObject t = SafeRead(SetupServer.KmhConfigPath(dir, "Transport"));
            if (t != null) c.ApiPort = (int?)t["KmhApiPort"] ?? c.ApiPort;
            c.GameBind = (string)s?["IP"];
            c.ApiBind = (string)t?["BindAddress"];
            // One question covers both ports, so "yes" is read only when both are local-only.
            c.ApiLocalOnly = c.GameBind == "127.0.0.1" && c.ApiBind == "127.0.0.1";
            if (SafeRead(SetupServer.KmhConfigPath(dir, "Staff"))?["Owners"] is JArray owners && owners.Count > 0) c.Owner = (string)owners[0] ?? "";
            JObject g = SafeRead(SetupServer.KmhConfigPath(dir, "Global"));
            JObject f = SafeRead(SetupServer.KmhConfigPath(dir, "Features"));
            // The owner's current choice; with no Global.json nobody has chosen yet, so it stays off until they say yes.
            c.GlobalIdentity = g != null && ((bool?)g["BackendIdentity"] ?? false) && ((bool?)f?["GuildFederation"] ?? true);
            JObject mods = SafeRead(SetupServer.KmhConfigPath(dir, "Mods"));
            if (mods != null) c.RimWorld = (string)mods["RimWorldVersion"] ?? c.RimWorld;
            JObject e = SafeRead(SetupServer.KmhConfigPath(dir, "Economy"));
            if (e != null) c.Economy = (string)e["EconomyMode"] ?? c.Economy;
            JObject d = SafeRead(SetupServer.KmhConfigPath(dir, "Discord"));
            if (d != null)
            {
                c.DiscordTokenSaved = !string.IsNullOrEmpty((string)d["Bot"]?["Token"]);
                c.Discord = (bool?)d["Enabled"] == true;
                c.DiscordGuild = (string)d["Bot"]?["GuildId"] ?? "";
                c.DiscordChat = (string)d["Channels"]?["Chat"] ?? "";
                c.DiscordNews = (string)d["Channels"]?["Announcements"] ?? "";
                c.DiscordStaff = (string)d["Channels"]?["Admin"] ?? "";
            }
            return c;
        }

        // Players can sign in through the server's private identity or its public listing on Global.
        public static bool SignInReady(string dir)
            => ReadChoices(dir).GlobalIdentity || (bool?)SafeRead(SetupServer.KmhConfigPath(dir, "Global"))?["Enabled"] == true;

        private static JObject SafeRead(string path) { try { return SetupServer.ReadJson(path); } catch { return null; } }

        // Which release the server executable came from, by its own bytes: the record setup wrote when it installed it,
        // else the executable digests in the release table. Unknown is reported, not refused.
        public static string RwtVersionOf(string dir, out string exe)
        {
            exe = Path.Combine(dir, SetupRwt.ServerExeName(SetupServer.Windows));
            if (!File.Exists(exe)) return null;
            string want = SetupRwt.Sha256Of(exe);
            try
            {
                JObject rec = SetupServer.ReadJson(Path.Combine(dir, SetupRwt.InstalledRecord));
                if (rec != null && (string)rec["sha256"] == want) return (string)rec["version"];
            }
            catch { }
            return SetupRwt.ByExeDigest(want, SetupServer.Windows)?.Version ?? "unrecognised";
        }

        // Unpacked DLLs or a hosting-panel rename, found the way the launcher finds them; null when there is none.
        public static string OtherRwtLayout(string dir)
        {
            try
            {
                RwtDiscovery.Result r = RwtDiscovery.Locate(dir, Path.Combine(dir, ".rwt-runtime"));
                if (r.LooseLayout) return $"{r.ServerDll} (unpacked files)";
                return r.SelectedExe != null ? Path.GetFileName(r.SelectedExe) : null;
            }
            catch { return null; }
        }

        // Prints one line per check; returns how many need the owner's attention.
        public static int Verify(string dir, SetupIo io, ServerChoices expected, bool expectGenerated)
        {
            int problems = 0;
            string rwt = RwtVersionOf(dir, out string exe);
            if (rwt != null) io.Ok($"{Path.GetFileName(exe)} present{(rwt == "unrecognised" ? "" : $" (RimWorld Together {rwt})")}");
            else if (OtherRwtLayout(dir) is string other) io.Ok($"RimWorld Together server found: {other}");
            else { io.Fail($"{Path.GetFileName(exe)} (the RimWorld Together server) is missing"); problems++; }
            // RWT's own first start writes a ServerConfig.json that is listed in its public browser and sends telemetry.
            if (!File.Exists(SetupServer.RwtConfig(dir, "ServerConfig.json")))
            {
                io.Warn("Configs/ServerConfig.json does not exist: RimWorld Together's next start would create one that lists this server in its public browser and sends telemetry. Run 'KMHServerAddon setup configure' first.");
                problems++;
            }

            List<string> rwtBad = SetupServer.ValidateRwtConfigs(dir);
            foreach (string b in rwtBad) { io.Fail($"RimWorld Together setting file {b}"); problems++; }
            if (rwtBad.Count == 0 && Directory.Exists(Path.Combine(dir, "Configs"))) io.Ok("RimWorld Together settings are valid");

            if (expectGenerated)
            {
                List<string> bad = SetupServer.ValidateKmhConfigs(dir, out List<string> shallow);
                foreach (string b in bad) { io.Fail($"Colony Nexus setting file {b}"); problems++; }
                int present = SetupServer.KmhConfigs.Count(k => File.Exists(SetupServer.KmhConfigPath(dir, k.Name)));
                if (bad.Count == 0) io.Ok($"Colony Nexus settings are valid ({present} of {SetupServer.KmhConfigs.Length} files)");
                if (shallow.Count > 0) io.Info($"checked as JSON only here, fully at server start: {string.Join(", ", shallow)}");
            }

            ServerChoices now = ReadChoices(dir);
            if (expected != null && expectGenerated)
            {
                if (now.GamePort != expected.GamePort || now.ApiPort != expected.ApiPort) { io.Fail("the ports in the files differ from your answers"); problems++; }
                if (now.RimWorld != expected.RimWorld) { io.Fail($"Colony Nexus expects RimWorld {now.RimWorld}, you chose {expected.RimWorld}"); problems++; }
            }
            if (now.GamePort == now.ApiPort) { io.Fail($"the game port and the Colony Nexus port are both {now.GamePort}"); problems++; }

            bool running = SetupServer.RunningServers(dir).Count > 0;
            if (!running)
            {
                if (SetupServer.PortFree(now.GamePort)) io.Ok($"game port {now.GamePort} is free on this computer");
                else { io.Warn($"game port {now.GamePort} is used by another program; the server will not start until it is free or you choose another"); problems++; }
                if (SetupServer.PortFree(now.ApiPort)) io.Ok($"Colony Nexus port {now.ApiPort} is free on this computer");
                else { io.Warn($"Colony Nexus port {now.ApiPort} is used by another program"); problems++; }
            }
            else io.Ok("the server is running from this folder");

            if (File.Exists(Path.Combine(dir, "KMH-Data", "DAMAGED.txt")))
            {
                io.Fail("KMH-Data/DAMAGED.txt exists: a data file could not be read at the last start. Read that file, then 'kmh doctor' in the console.");
                problems++;
            }
            if (MediaToolsPresent(dir))
            {
                io.Ok("media tools installed (any video posted in chat plays in game)");
                int age = YtDlpAgeDays(dir);
                if (age > YtDlpMaxDays)
                    io.Warn($"yt-dlp is {age} days old: YouTube changes often and an old one stops fetching from it ('setup check' replaces it)");
            }
            else io.Warn("media tools not installed: videos play in game only when a player's game can decode them as posted (run 'setup check' to install)");
            io.Info("Reachability from other computers is not tested here: it depends on your router and firewall.");
            return problems;
        }

        public static int CheckAndRepair(string dir, SetupIo io, Dictionary<string, string> opts)
        {
            if (!HasServer(dir)) throw new SetupAbort("There is no server in this folder yet. Choose 'Create a new server' first.");
            io.Title("Checking this server");
            int problems = Verify(dir, io, null, SetupServer.KmhGenerated(dir));
            int fixedCount = 0;
            // Checking is read-only; a repair must not race a running server's own saves.
            bool stopped = false;
            void EnsureStopped() { if (!stopped) { SetupServer.RefuseIfRunning(dir, opts, "repair it"); stopped = true; } }

            string exe = Path.Combine(dir, SetupRwt.ServerExeName(SetupServer.Windows));
            if (!File.Exists(exe) && OtherRwtLayout(dir) == null)
            {
                EnsureStopped();
                ServerChoices c = ReadChoices(dir);
                RwtRelease rel = SetupRwt.NewestFor(c.RimWorld) ?? SetupRwt.NewestFor("1.7");
                if (io.YesNo("repair.download_rwt", $"Download RimWorld Together {rel.Version} (checksum-verified) now?", true))
                {
                    RwtZip zip = opts.TryGetValue("rwt-zip", out string z)
                        ? SetupRwt.VerifyLocal(z, SetupServer.Windows, io) : SetupRwt.Download(rel, SetupServer.Windows, io);
                    SetupRwt.ExtractServer(zip, dir, SetupServer.Windows, io);
                    fixedCount++;
                }
            }

            foreach (var cfg in SetupServer.KmhConfigs)
            {
                string path = SetupServer.KmhConfigPath(dir, cfg.Name);
                if (!File.Exists(path)) continue;
                string json = File.ReadAllText(path);
                if (SetupServer.LoadTest(cfg.Sample, json, out string err, out _)) continue;
                EnsureStopped();
                io.Say();
                io.Warn($"{cfg.Name} settings ({Path.GetRelativePath(dir, path)}) cannot be read: {err}");
                string fromBackup = NewestBackupOf(dir, cfg.RelativePath, cfg.Sample);
                if (fromBackup != null && io.YesNo($"repair.{cfg.Name.ToLowerInvariant()}", $"Restore it from the server's backup {Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(fromBackup)))}? (the broken file is kept as .broken)", true))
                {
                    KeepBroken(path);
                    SetupServer.WriteAtomic(path, t => File.Copy(fromBackup, t, overwrite: true));
                    io.Ok($"{cfg.Name} restored from the backup");
                    fixedCount++;
                }
                else if (cfg.Name is not ("Global" or "Staff" or "Discord")
                         && io.YesNo($"repair.{cfg.Name.ToLowerInvariant()}_defaults", $"Replace it with the default {cfg.Name} settings? (the broken file is kept as .broken)", fromBackup == null))
                {
                    object def;
                    try { def = cfg.Sample(); }
                    catch (Exception ex) when (SetupServer.NeedsRwt(ex)) { io.Info($"{cfg.Name}'s defaults can only be written by the server itself: rename the broken file and start the server once."); continue; }
                    KeepBroken(path);
                    SetupServer.WriteAtomic(path, t => File.WriteAllText(t, JsonConvert.SerializeObject(def, Formatting.Indented)));
                    io.Ok($"{cfg.Name} reset to defaults");
                    fixedCount++;
                }
                else if (cfg.Name is "Global" or "Staff" or "Discord")
                    io.Info($"{cfg.Name} holds this server's identity or credentials, so setup will not reset it. Fix the line shown above by hand.");
            }

            if (!MediaToolsPresent(dir))
            {
                if (SetupServer.MayBeRunning(dir, opts))
                    io.Info("Media tools are not installed. This server may be running (started from this folder, or its port is in use), so setup does not install them now: stop it and run 'setup check' again (with --force if another program holds the port).");
                else OfferMediaInstall(dir, io);
            }
            else if (YtDlpAgeDays(dir) > YtDlpMaxDays)
            {
                if (SetupServer.MayBeRunning(dir, opts))
                    io.Info("yt-dlp is out of date. This server may be running, so setup does not replace it now: stop it and run 'setup check' again.");
                else OfferMediaInstall(dir, io, refreshYtDlp: true);
            }

            io.Say();
            if (problems == 0 && fixedCount == 0) io.Say("No problems found.");
            else io.Say($"{problems} problem(s) found, {fixedCount} repaired. Run 'KMHServerAddon setup check' again to confirm.");
            return problems == 0 || fixedCount > 0 ? 0 : 3;
        }

        // A second repair in the same second (after one that stopped) gets its own name instead of failing on the first's.
        private static void KeepBroken(string path)
        {
            string b = path + ".broken-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
            for (int n = 2; File.Exists(b); n++) b = path + ".broken-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + n;
            File.Copy(path, b, overwrite: false);
        }

        // The newest copy among the server's own boot backups that still loads through the real setting class.
        private static string NewestBackupOf(string dir, string relative, Func<object> sample)
        {
            string root = Path.Combine(dir, "KMH-Data-Backups");
            if (!Directory.Exists(root)) return null;
            foreach (string b in Directory.GetDirectories(root).OrderByDescending(x => x, StringComparer.Ordinal))
            {
                string candidate = Path.Combine(b, "KMH-Data", relative.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(candidate)) candidate = Path.Combine(b, relative.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(candidate)) continue;
                try { if (SetupServer.LoadTest(sample, File.ReadAllText(candidate), out _, out _)) return candidate; } catch { }
            }
            return null;
        }

        // Runs the bundled installer only after an explicit yes, and only if it is the exact script this package shipped.
        public static void OfferMediaInstall(string dir, SetupIo io, bool refreshYtDlp = false)
        {
            string name = SetupServer.Windows ? "get-media-tools.ps1" : "get-media-tools.sh";
            string script = Path.Combine(dir, "Tools", name);
            io.Say();
            if (refreshYtDlp)
            {
                io.Info($"yt-dlp is {YtDlpAgeDays(dir)} days old. YouTube changes often, and an old yt-dlp stops fetching from it.");
                io.Info("The installer replaces it with its LATEST official GitHub build, checked against the publisher's checksum list;");
                io.Info("ffmpeg and ffprobe are kept.");
            }
            else
            {
                io.Info("Recommended: the server converts videos players post (any common format) into one every player's game plays.");
                io.Info("That needs yt-dlp, ffmpeg and ffprobe (free, about 300 MB). The installer downloads their LATEST official");
                io.Info("GitHub builds - checked against the publishers' own checksum lists, not pinned like RimWorld Together - into");
                io.Info("this server's Tools folder only; nothing else is installed.");
            }
            if (!File.Exists(script)) { io.Warn($"Tools/{name} is missing from this folder"); return; }
            if (!string.Equals(SetupRwt.Sha256Of(script), MediaInstallerSha256[name], StringComparison.OrdinalIgnoreCase))
            {
                io.Warn($"Tools/{name} differs from the one this package shipped, so setup will not run it. Run it yourself if you changed it on purpose.");
                return;
            }
            if (refreshYtDlp ? !io.YesNo("media.refresh_ytdlp", "Replace yt-dlp with the current release now?", true)
                             : !io.YesNo("media.install", "Download the media tools now?", true))
            {
                io.Info(SetupServer.Windows
                    ? $"Later: powershell -NoProfile -ExecutionPolicy Bypass -File \"{script}\"{(refreshYtDlp ? " -YtDlpMaxDays " + YtDlpMaxDays : "")}   (then restart the server)"
                    : $"Later: {(refreshYtDlp ? "YT_MAX_DAYS=" + YtDlpMaxDays + " " : "")}bash \"{script}\"   (then restart the server)");
                return;
            }
            var psi = SetupServer.Windows
                ? new ProcessStartInfo("powershell.exe") { ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script } }
                : new ProcessStartInfo("bash") { ArgumentList = { script } };
            if (refreshYtDlp)
            {
                if (SetupServer.Windows) { psi.ArgumentList.Add("-YtDlpMaxDays"); psi.ArgumentList.Add(YtDlpMaxDays.ToString()); }
                else psi.Environment["YT_MAX_DAYS"] = YtDlpMaxDays.ToString();
            }
            psi.UseShellExecute = false;
            psi.WorkingDirectory = Path.Combine(dir, "Tools");
            using Process p = Process.Start(psi);
            p?.WaitForExit();
            if (refreshYtDlp)
            {
                int age = YtDlpAgeDays(dir);
                if (age >= 0 && age <= YtDlpMaxDays) io.Ok("yt-dlp replaced; it is picked up at the next server start");
                else io.Warn($"yt-dlp was not replaced (exit code {p?.ExitCode}); the old one is kept. The installer's output above says why.");
            }
            else if (MediaToolsPresent(dir))
            {
                if (!SetupServer.Windows)
                    foreach (string f in new[] { "yt-dlp", "ffmpeg", "ffprobe" }) SetupRwt.MakeExecutable(Path.Combine(dir, "Tools", f));
                io.Ok("media tools installed; they are picked up at the next server start");
                SetupServer.SetVideoPlayback(dir, true, io);
            }
            else io.Warn($"the installer finished but the tools are not in Tools/ (exit code {p?.ExitCode}). Its output above says why.");
        }
    }
}
