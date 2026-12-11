using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Setup
{
    // "KMHServerAddon setup": the guided way to create, update, check, change, back up and restore a server in this folder.
    internal static class SetupMain
    {
        internal const string JournalName = ".colony-nexus-setup.json";

        public static int Run(string[] args)
        {
            string dir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string mode = null;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith("--", StringComparison.Ordinal))
                {
                    string k = a.Substring(2);
                    bool flag = k == "yes" || k == "no-start-check" || k == "help" || k == "force";
                    opts[k] = flag ? "true" : (i + 1 < args.Length ? args[++i] : "");
                }
                else if (mode == null) mode = a.ToLowerInvariant();
            }
            if (opts.ContainsKey("help")) { PrintHelp(); return 0; }
            if (opts.TryGetValue("dir", out string target))
            {
                if (string.IsNullOrWhiteSpace(target) || !Directory.Exists(target)) { Console.Error.WriteLine($"No folder at '{target}'."); return 2; }
                dir = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }

            JObject answers = null;
            if (opts.TryGetValue("answers", out string ansFile))
            {
                try { answers = JObject.Parse(File.ReadAllText(ansFile)); }
                catch (Exception ex) { Console.Error.WriteLine($"Could not read the answers file: {ex.GetType().Name}."); return 2; }
            }
            using var io = new SetupIo(answers, opts.ContainsKey("yes"));
            io.OpenLog(dir);
            try
            {
                io.Say();
                io.Say($"Welcome to Colony Nexus Server Setup! (Colony Nexus {KmhVersion.Display})");
                io.Say($"Server folder: {dir}");
                if (io.LogPath != null) io.Say($"A log of this run (no passwords or tokens) is written to {Path.GetRelativePath(dir, io.LogPath)}");
                if (!Environment(dir, io)) return 1;

                mode ??= ResumeOrMenu(dir, io);
                int code;
                switch (mode)
                {
                    case "install": code = Install(dir, io, opts); break;
                    case "new": code = NewServer(dir, io, opts); break;
                    case "update": code = SetupBackup.Update(dir, io, opts); break;
                    case "rollback": code = SetupBackup.Rollback(dir, io, opts); break;
                    case "check": case "repair": code = SetupChecks.CheckAndRepair(dir, io, opts); break;
                    case "configure": code = Configure(dir, io, opts); break;
                    case "backup": code = SetupBackup.Backup(dir, io, "manual", opts) != null ? 0 : 1; break;
                    case "restore": code = SetupBackup.Restore(dir, io, opts); break;
                    case "quit": return 0;
                    default: io.Say($"Unknown setup mode '{mode}'."); PrintHelp(); return 2;
                }
                // Only after a run that worked and added a backup or moved data aside.
                if (code is 0 or 3 && SetupBackup.UsedThisRun.Count > 0) SetupBackup.Prune(dir, io);
                return code;
            }
            catch (SetupAbort a)
            {
                io.Say();
                io.Fail(a.Message);
                io.Say("Setup stopped. Nothing else was changed; run it again when the problem is fixed.");
                return 1;
            }
            catch (Exception ex)
            {
                io.Say();
                io.Fail($"Unexpected problem: {ex.GetType().Name}: {ex.Message}");
                io.Say("Setup stopped. Your server's data was not deleted. Please report this with the setup log.");
                return 1;
            }
        }

        private static void PrintHelp()
        {
            Console.WriteLine("Usage: KMHServerAddon setup [new|update|install|check|configure|backup|restore|rollback] [options]");
            Console.WriteLine("  (no mode)            ask what to do");
            Console.WriteLine("  --answers <file>     read answers from a JSON file (for unattended installs)");
            Console.WriteLine("  --yes                take the default for every question that has no answer");
            Console.WriteLine("  --rwt-zip <file>     use a RimWorld Together server zip you already downloaded (checksum-verified)");
            Console.WriteLine("  --package <zip>      update/install: the Colony Nexus server package (the -selfcontained zip), checked");
            Console.WriteLine("                       against the release's SHA256SUMS when that file is beside it");
            Console.WriteLine("  --sha256 <checksum>  update/install: the package's published SHA-256; setup stops if it differs");
            Console.WriteLine("  --dir <folder>       work on the server in that folder instead of this one");
            Console.WriteLine("  --backup <name>      restore: the setup backup to restore (default: ask)");
            Console.WriteLine("  --no-start-check     new: skip the first start (configs are then written by your first real start)");
            Console.WriteLine("  --force              go ahead although this server's ports are in use (only if another program holds them)");
            Console.WriteLine("  install              what the download scripts run: a new server in an empty folder, else an update");
            Console.WriteLine("Players sign in with Steam through Colony Nexus Global: setup registers the server there privately, never listed, unless you answer no.");
            Console.WriteLine("RimWorld Together's public listing and telemetry stay off unless you answer yes.");
            Console.WriteLine($"Setup keeps its {SetupBackup.KeepAutomatic} newest automatic backups, the newest full one and every 'setup backup' in KMH-Data-Backups/.setup (SETUP.txt has the rule).");
        }

        // Only x64 Windows and Linux: the RimWorld Together servers setup pins and is tested with.
        private static bool Environment(string dir, SetupIo io)
        {
            io.Title("Step 1 - Your computer");
            bool win = OperatingSystem.IsWindows(), linux = OperatingSystem.IsLinux();
            Architecture arch = RuntimeInformation.OSArchitecture;
            io.Ok($"{(win ? "Windows" : linux ? "Linux" : RuntimeInformation.OSDescription)} ({arch}), {RuntimeInformation.OSDescription}");
            if (!win && !linux) { io.Fail("RimWorld Together servers run on Windows or Linux only."); return false; }
            if (arch != Architecture.X64)
            {
                io.Fail($"This computer is {arch}. Setup supports 64-bit Intel/AMD (x64) computers, the only ones it is tested on. On other hardware, set up by hand: see \"Manual setup\" in SETUP.txt.");
                return false;
            }
            io.Ok($".NET runtime {System.Environment.Version} is working (this setup is running on it)");
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(dir));
                long freeMb = drive.AvailableFreeSpace / (1024 * 1024);
                if (freeMb < 1024) io.Warn($"Only {freeMb} MB free on this disk. A server needs about 400 MB plus room for saves and backups.");
                else io.Ok($"{freeMb / 1024} GB free on this disk");
            }
            catch { }
            string probe = Path.Combine(dir, ".setup-write-test");
            try { File.WriteAllText(probe, "ok"); File.Delete(probe); io.Ok("this folder is writable"); }
            catch { io.Fail($"Setup cannot write to {dir}. Move the server folder somewhere your account can write, or fix the folder's permissions."); return false; }
            if (!File.Exists(Path.Combine(dir, SetupServer.AddonExe)))
                io.Warn($"{SetupServer.AddonExe} is not in this folder. Run setup from the extracted Colony Nexus server package.");
            return true;
        }

        private static string ResumeOrMenu(string dir, SetupIo io)
        {
            JObject j = ReadJournal(dir);
            // A new-server run whose server has since been played on is over, whatever the journal says.
            bool stale = j != null && (string)j["mode"] == "new" && SetupChecks.HasPlayerData(dir);
            if (j != null && !stale && !((string)j["state"] ?? "").StartsWith("done", StringComparison.Ordinal))
            {
                io.Say();
                io.Warn($"A previous setup ({j["mode"]}) stopped before it finished (at: {j["step"]}).");
                // Those need the package they were installing, which only the command line names; nothing else runs over a half-done one.
                if ((string)j["mode"] is "install" or "update")
                    throw new SetupAbort("Finish it first: run the same command again with --package <the same Colony Nexus zip> (the download script does this), or 'KMHServerAddon setup rollback' to undo an update.");
                else
                {
                    io.Info("Every step is safe to repeat, so continuing picks up where it stopped.");
                    if (io.YesNo("resume", "Continue that setup?", true)) return (string)j["mode"];
                }
            }
            bool exists = SetupChecks.HasServer(dir);
            io.Say();
            return io.Choice("mode", "What would you like to do?", new[]
            {
                ("new", "Create a new server" + (exists ? " (this folder already has one - choose another option)" : "")),
                ("update", "Update this server to a new Colony Nexus package"),
                ("check", "Check this server and repair problems"),
                ("configure", "Change this server's settings"),
                ("backup", "Back up this server's data"),
                ("restore", "Restore a backup"),
                ("quit", "Quit"),
            }, exists ? "check" : "new");
        }

        internal static JObject ReadJournal(string dir)
        {
            try { string p = Path.Combine(dir, JournalName); return File.Exists(p) ? JObject.Parse(File.ReadAllText(p)) : null; }
            catch { return null; }
        }

        internal static void WriteJournal(string dir, string mode, string step, string state = "running")
        {
            var j = ReadJournal(dir) ?? new JObject { ["started_utc"] = DateTime.UtcNow.ToString("o") };
            j["mode"] = mode; j["step"] = step; j["state"] = state; j["updated_utc"] = DateTime.UtcNow.ToString("o");
            j["colony_nexus"] = KmhVersion.Display;
            SetupServer.WriteJson(Path.Combine(dir, JournalName), j, keepBackup: false);
        }

        // What the download scripts run (from a staging copy): one place decides between a new server and an update.
        private static int Install(string dir, SetupIo io, Dictionary<string, string> opts)
        {
            if (!opts.TryGetValue("package", out string p) || string.IsNullOrWhiteSpace(p)) throw new SetupAbort("install needs --package <the Colony Nexus zip>.");
            io.Title("Checking the package");
            SetupPackage pkg = SetupPackage.Load(p, opts, io);
            JObject j = ReadJournal(dir);
            bool unpacking = j != null && (string)j["mode"] == "install" && (string)j["state"] == "running";
            if (!unpacking && (SetupChecks.HasServer(dir) || File.Exists(Path.Combine(dir, SetupServer.AddonExe))))
                return SetupBackup.Update(dir, io, opts);
            var others = Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName)
                .Where(n => n is not ("KMH-Data-Backups" or "Logs" or JournalName)).ToList();
            if (!unpacking && others.Count > 0)
                throw new SetupAbort($"{dir} is not empty and holds no server ({others[0]}, ...). Choose an empty folder for a new server.");
            io.Title("Unpacking Colony Nexus");
            WriteJournal(dir, "install", "unpack");
            using (var z = pkg.Open())
                foreach (var e in z.Entries)
                {
                    if (e.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                    string rel = e.FullName.Replace('\\', '/');
                    if (!SetupBackup.SafeRelative(rel)) throw new SetupAbort($"The package contains an unsafe path ({rel}).");
                    string to = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    System.IO.Compression.ZipFileExtensions.ExtractToFile(e, to, overwrite: true);
                }
            if (!SetupServer.Windows) foreach (string f in new[] { "KMHServerAddon", "createdump", "setup.sh" }) SetupRwt.MakeExecutable(Path.Combine(dir, f));
            io.Ok($"unpacked into {dir}");
            return NewServer(dir, io, opts);
        }

        internal static int NewServer(string dir, SetupIo io, Dictionary<string, string> opts)
        {
            if (SetupChecks.HasPlayerData(dir))
                throw new SetupAbort("This folder already holds a server with world or player data. Setup will not create a new server over it. Choose 'Update', 'Check' or 'Change settings', or use an empty folder for a new server.");
            SetupServer.RefuseIfRunning(dir, opts, "set it up again");
            WriteJournal(dir, "new", "compatibility");

            // Step 2
            io.Title("Step 2 - RimWorld and RimWorld Together versions");
            io.Info("Every player and the server must use the same RimWorld version and the same RimWorld Together release.");
            bool win = SetupServer.Windows;
            string rwtZip = opts.TryGetValue("rwt-zip", out string z) ? z : null;
            RwtRelease rel;
            if (rwtZip != null)
            {
                rel = SetupRwt.VerifyLocal(rwtZip, win, io).Release;
                io.Info($"That release is for RimWorld {rel.RimWorld}: {rel.Note}.");
            }
            else
            {
                string rw = io.Choice("rimworld", "Which RimWorld version will your players use?", new[]
                {
                    ("1.7", $"RimWorld 1.7 - RimWorld Together {SetupRwt.NewestFor("1.7").Version}"),
                    ("1.6", $"RimWorld 1.6 - RimWorld Together {SetupRwt.NewestFor("1.6").Version}"),
                }, "1.7");
                string pinned = io.Ask("rwt_version", "RimWorld Together release (press Enter for the recommended one)", SetupRwt.NewestFor(rw).Version, v =>
                {
                    RwtRelease r = SetupRwt.ByVersion(v);
                    if (r == null) return $"Unknown release. Supported for RimWorld {rw}: {string.Join(", ", SetupRwt.Releases.Where(x => x.RimWorld == rw).Select(x => x.Version))}.";
                    return r.RimWorld == rw ? null : $"RimWorld Together {r.Version} is for RimWorld {r.RimWorld}, not {rw}.";
                });
                rel = SetupRwt.ByVersion(pinned);
            }
            io.Ok($"RimWorld {rel.RimWorld} with RimWorld Together {rel.Version} ({rel.Note})");
            io.Info("Players get RimWorld Together from the Steam Workshop; its current version must be this release.");

            // Step 3
            WriteJournal(dir, "new", "server settings");
            var c = new ServerChoices { RimWorld = rel.RimWorld };
            AskServerSettings(io, c, fresh: true);

            // Step 4
            AskFeatureSettings(io, c);

            // Step 5
            io.Title("Step 5 - Installing");
            // Settings already here (a server set up but not yet played) are saved before they are rewritten.
            if (Directory.Exists(Path.Combine(dir, "Configs")) || Directory.Exists(Path.Combine(dir, "KMH-Data", "Config")))
                SetupBackup.Backup(dir, io, "before-new", opts, configsOnly: true);
            WriteJournal(dir, "new", "rimworld together");
            if (SetupChecks.RwtVersionOf(dir, out _) == rel.Version) io.Ok($"RimWorld Together {rel.Version} is already installed here");
            else
            {
                // A zip checked at step 2 is read and checked again, and the server comes from those bytes: the file could
                // have changed while the questions were answered.
                RwtZip zip = rwtZip != null ? SetupRwt.VerifyLocal(rwtZip, win, io) : SetupRwt.Download(rel, win, io);
                if (zip.Release != rel)
                    throw new SetupAbort($"{Path.GetFileName(rwtZip)} changed while setup was running: it is now RimWorld Together {zip.Release.Version}, not {rel.Version} as at step 2. Nothing was installed; run setup again.");
                SetupRwt.ExtractServer(zip, dir, win, io);
            }

            WriteJournal(dir, "new", "settings");
            SetupServer.WriteRwtConfigs(dir, c, io, fresh: true);
            SetupServer.WritePreStart(dir, c, io);

            bool started = false;
            if (!opts.ContainsKey("no-start-check"))
            {
                WriteJournal(dir, "new", "first start");
                if (!SetupServer.PortFree(c.GamePort) || !SetupServer.PortFree(c.ApiPort))
                    throw new SetupAbort($"Port {c.GamePort} or {c.ApiPort} is already in use on this computer. Close what uses it, or run setup again and pick other ports.");
                SetupServer.BootResult b = SetupServer.FirstBoot(dir, io);
                started = b.Ready && !b.NotOperational;
                if (started && b.ListeningPort != c.GamePort)
                { started = false; b.Problem = $"RimWorld Together listened on port {b.ListeningPort}, not on {c.GamePort}"; }
                if (!started)
                    throw new SetupAbort($"The first start did not complete: {b.Problem}. The full output is in {Path.GetRelativePath(dir, b.LogFile)}. Run 'KMHServerAddon setup check' after fixing it.");
                io.Ok($"the server started and was ready (output: {Path.GetRelativePath(dir, b.LogFile)})");
                WriteJournal(dir, "new", "colony nexus settings");
                SetupServer.ApplyKmhChoices(dir, c, io);
            }
            else io.Warn("first start skipped: Colony Nexus writes its settings on your first real start; run 'setup configure' afterwards.");

            bool unit = SetupServer.WriteStartFiles(dir, c, io);
            SetupChecks.OfferMediaInstall(dir, io);
            if (started) SetupServer.SetVideoPlayback(dir, SetupChecks.MediaToolsPresent(dir), io);

            // Step 6
            WriteJournal(dir, "new", "verification");
            io.Title("Step 6 - Checking the result");
            int problems = SetupChecks.Verify(dir, io, c, expectGenerated: started);
            if (unit) OfferService(dir, io, c);
            else if (SetupServer.Windows) ExplainWindowsStartup(io);

            WriteJournal(dir, "new", "finished", problems == 0 ? "done" : "done-with-warnings");
            Finish(dir, io, c, rel);
            return problems == 0 ? 0 : 3;
        }

        internal static void AskServerSettings(SetupIo io, ServerChoices c, bool fresh)
        {
            io.Title("Step 3 - Your server");
            c.Name = io.Ask("server.name", "Server name (shown to players)", c.Name, v => v.Length is >= 1 and <= 64 ? null : "Use 1 to 64 characters.");
            c.Description = io.Ask("server.description", "Short description (optional)", c.Description ?? "", v => v.Length <= 200 ? null : "Keep it under 200 characters.");
            c.ListPublicly = io.YesNo("server.public", "List this server in RimWorld Together's public server browser?", c.ListPublicly);
            if (c.ListPublicly)
            {
                io.Info("Listing in the browser needs RimWorld Together's server telemetry, so it is turned on as well.");
                c.Telemetry = true;
                io.Info("People outside your home network can only join if your router forwards the game and Colony Nexus ports to this computer (see the end of setup).");
            }
            else c.Telemetry = io.YesNo("server.telemetry", "Send RimWorld Together's anonymous server telemetry anyway?", c.Telemetry);
            c.MaxPlayers = io.Number("server.max_players", "Most players online at once", c.MaxPlayers, 1, 500);
            c.Owner = io.Ask("server.owner", "Your RimWorld Together account name, exactly as you log in (you become the Colony Nexus owner; empty = set later)", c.Owner ?? "",
                v => v.Length <= 64 && !v.Any(char.IsControl) ? null : "Use the account name only (up to 64 characters).").Trim();
            c.Password = io.Secret("server.password", "Server password players must type to join");
            c.AllowAllMods = io.YesNo("server.allow_all_mods", "Let players join with any mods? (Simplest for friends. No: you pick required and allowed mods in game the first time you join as admin)", fresh && c.ListPublicly ? false : c.AllowAllMods);

            io.Say();
            io.Info("Ports: players connect to the game port; the Colony Nexus port carries trade, chat and the rest.");
            c.GamePort = AskPort(io, "server.game_port", "Game port", fresh ? 25555 : c.GamePort);
            c.ApiPort = AskPort(io, "server.api_port", "Colony Nexus port", fresh ? 5099 : c.ApiPort, avoid: c.GamePort);
            if (fresh || !c.BindsMixed)
            {
                c.KeepBinds = false;
                c.ApiLocalOnly = io.YesNo("server.local_only", "Only allow connections from this computer, on both ports? (testing only - choose n for a real server)", c.ApiLocalOnly);
                return;
            }
            // One port local-only and the other open: the answer sets both, and only Enter keeps each as it is.
            io.Info($"The two ports are set differently now: the game port listens on {SetupServer.DescribeBind(c.GameBind)},");
            io.Info($"the Colony Nexus port on {SetupServer.DescribeBind(c.ApiBind)}.");
            string v = io.Ask("server.local_only", "Only allow connections from this computer? (y: both ports this computer only; n: both ports open to other computers; Enter: keep each as it is)", "keep",
                s => s.ToLowerInvariant() is "keep" or "y" or "yes" or "true" or "n" or "no" or "false" ? null : "Please answer y, n, or press Enter to keep both as they are.").ToLowerInvariant();
            c.KeepBinds = v == "keep";
            c.ApiLocalOnly = v is "y" or "yes" or "true";
            io.Info(c.KeepBinds ? "Both ports keep their current setting."
                : c.ApiLocalOnly ? "Both ports: this computer only (127.0.0.1)." : "Both ports: open to other computers.");
        }

        private static int AskPort(SetupIo io, string key, string label, int def, int avoid = -1)
        {
            int suggested = def;
            if (!SetupServer.PortFree(suggested) || suggested == avoid)
            {
                int next = SetupServer.NextFreePort(suggested + 1 == avoid ? suggested + 2 : suggested + 1);
                if (next > 0) { io.Warn($"port {suggested} is in use on this computer; {next} is free"); suggested = next; }
            }
            return io.Number(key, label, suggested, 1024, 65535);
        }

        internal static void AskFeatureSettings(SetupIo io, ServerChoices c)
        {
            io.Title("Step 4 - Colony Nexus features");
            io.Info("Every feature is on with the recommended (Balanced) settings. Details: KMH-Data/Config/README.txt after setup.");
            var modes = new List<(string Value, string Label)>
            {
                ("Balanced", "Balanced (recommended): deposit and withdraw from anywhere, 1% fee, 5 s cooldown"),
                ("Standard", "Standard: no fees, no cooldowns - for relaxed private servers"),
                ("Localized", "Localized: personal deposits from your colony, guild ones at a guild hall"),
                ("Hardcore", "Hardcore: only by caravan, 2% fee, blocked during raids"),
            };
            // A mode set by hand (such as Custom) is offered as it is, so pressing Enter keeps it.
            if (!modes.Any(m => string.Equals(m.Value, c.Economy, StringComparison.OrdinalIgnoreCase)))
                modes.Insert(0, (c.Economy, $"keep {c.Economy} (set in KMH-Data/Config/Economy.json)"));
            c.Economy = io.Choice("features.economy", "How should the treasury (silver and items stored outside the colony) work?", modes.ToArray(), c.Economy);
            io.Say();
            io.Info("Players sign in with Steam through Colony Nexus Global, so nobody can join until this server is registered there.");
            io.Info("Registering is private: at its first start the server registers with Colony Nexus Global (global.knappe0.games) and");
            io.Info("keeps a heartbeat, but is never listed ('kmh global setup' lists it later if you want). It also enables Guild Federation.");
            c.GlobalIdentity = io.YesNo("features.global_identity", "Register this server with Colony Nexus Global (needed for anyone to join)?", true);

            io.Say();
            io.Info("Discord is optional: Colony Nexus can post server events and chat to your Discord with a bot you create.");
            c.Discord = io.YesNo("features.discord", "Connect a Discord bot?", c.Discord);
            if (c.Discord)
            {
                io.Info("The bot token is a password. Safest: leave it empty here and give the server the KMH_DISCORD_BOT_TOKEN environment variable,");
                io.Info("which is never written to disk. Pasting it here stores it in KMH-Data/Config/Discord/DiscordConfig.json.");
                c.DiscordToken = io.Secret("features.discord_token", c.DiscordTokenSaved
                    ? "New bot token (leave empty to keep the saved one)" : "Bot token to store in the file");
                c.DiscordGuild = io.Ask("features.discord_guild", "Your Discord server id (right-click the server with Developer Mode on, Copy Server ID)", c.DiscordGuild ?? "",
                    v => v.Length == 0 || v.All(char.IsDigit) ? null : "A server id is digits only.");
                if (string.IsNullOrEmpty(c.DiscordToken) && c.DiscordTokenSaved) io.Info("Bot token unchanged.");
                else if (string.IsNullOrEmpty(c.DiscordToken)) io.Info("No token stored: set KMH_DISCORD_BOT_TOKEN for the server before you start it, or Discord stays offline.");
                io.Info("Channels: in Discord, right-click a channel (Developer Mode on) and Copy Channel ID. Enter keeps what is set, 'none' leaves it empty.");
                c.DiscordChat = AskChannel(io, "features.discord_chat_channel", "Channel for game chat (both ways)", c.DiscordChat);
                c.DiscordNews = AskChannel(io, "features.discord_announcements_channel", "Channel for announcements, leaderboards, the marketplace and site events", c.DiscordNews);
                c.DiscordStaff = AskChannel(io, "features.discord_admin_channel", "Private staff channel (alerts, reports and moderation replies name players)", c.DiscordStaff);
                io.Info("The bot needs the Message Content intent (Bot page). Roles and the other Discord options are in KMH-Data/Config/Discord/DiscordConfig.json.");
            }
            io.Info("Colony Nexus Global (the website and in-game server browser) is set up later with 'kmh global setup' in the server console.");
        }

        // A channel id is digits; "none" clears one that is set.
        private static string AskChannel(SetupIo io, string key, string label, string current)
        {
            string v = io.Ask(key, label, current ?? "", s => s.Length == 0 || s.Equals("none", StringComparison.OrdinalIgnoreCase) || s.Length is >= 15 and <= 22 && s.All(char.IsDigit)
                ? null : "A channel id is 15 to 22 digits (or 'none').");
            return v.Equals("none", StringComparison.OrdinalIgnoreCase) ? "" : v;
        }

        // A console program, not a Windows service: the logon start keeps its window, so Ctrl+C still saves before it stops.
        private static void ExplainWindowsStartup(SetupIo io)
        {
            io.Say();
            io.Info("To start the server when you log in to Windows: press Win+R, type shell:startup and press Enter, then put a");
            io.Info("shortcut to \"Start Colony Nexus Server.cmd\" in the folder that opens. Delete the shortcut to stop that again.");
            io.Info("(A Task Scheduler start at boot also works, but ending that task stops the server without saving.)");
        }

        private static void OfferService(string dir, SetupIo io, ServerChoices c)
        {
            string unit = SetupServer.ServiceName(c.Name, dir);
            io.Say();
            io.Info($"To run the server in the background and start it with the computer, install {unit}.service (needs root):");
            io.Info($"  sudo cp \"{dir}/{unit}.service\" /etc/systemd/system/ && sudo systemctl daemon-reload && sudo systemctl enable --now {unit}");
            io.Info($"Then: 'sudo systemctl stop {unit}' stops it (it saves first), 'journalctl -u {unit} -f' shows its output,");
            io.Info($"and '{dir}/server-console.sh kmh status' types a console command.");
        }

        private static void Finish(string dir, SetupIo io, ServerChoices c, RwtRelease rel)
        {
            io.Title("Step 7 - Finished");
            io.Say($"  Server folder:      {dir}");
            io.Say($"  RimWorld:           {rel.RimWorld}, RimWorld Together {rel.Version}");
            io.Say(SetupServer.Windows
                ? "  Start:              double-click \"Start Colony Nexus Server.cmd\" (or run KMHServerAddon.exe)"
                : $"  Start:              ./start-server.sh  (or as a service, see above)");
            io.Say("  Stop:               Ctrl+C in the server window - it saves before it exits");
            io.Say($"  Players connect to: this computer's address, port {c.GamePort}, in RimWorld Together's Join menu");
            io.Say($"                      (on this computer: 127.0.0.1:{c.GamePort})");
            io.Say("  Friends elsewhere:  your router must forward TCP " + c.GamePort + " and TCP " + c.ApiPort + " to this computer,");
            io.Say("                      and your firewall must allow them. Setup changed neither. Test from outside before");
            io.Say("                      telling players the server is public.");
            io.Say(string.IsNullOrWhiteSpace(c.Owner)
                ? "  Owner:              none yet - in the server console: kmh setup owner <your RimWorld Together name>"
                : $"  Owner:              {c.Owner} (Colony Nexus owner commands). RimWorld Together's own admin flag is separate:");
            if (!string.IsNullOrWhiteSpace(c.Owner)) io.Say("                      grant it with RimWorld Together's server console.");
            io.Say(SetupServer.Windows
                ? $"  Firewall (if asked): New-NetFirewallRule -DisplayName 'Colony Nexus' -Direction Inbound -Protocol TCP -LocalPort {c.GamePort},{c.ApiPort} -Action Allow   (admin PowerShell)"
                : $"  Firewall (if used):  sudo ufw allow {c.GamePort}/tcp && sudo ufw allow {c.ApiPort}/tcp");
            io.Say("  Backups:            the server backs up Colony Nexus data at every start (KMH-Data-Backups);");
            io.Say("                      'KMHServerAddon setup backup' saves world, players and settings together.");
            io.Say("  Update later:       KMHServerAddon setup update --package <new Colony Nexus zip>");
            io.Say("  Problems:           KMHServerAddon setup check   (and 'kmh doctor' in the running server's console)");
            io.Say("  Settings later:     KMHServerAddon setup configure");
        }

        private static int Configure(string dir, SetupIo io, Dictionary<string, string> opts)
        {
            if (!SetupChecks.HasServer(dir)) throw new SetupAbort("There is no server in this folder yet. Choose 'Create a new server' first.");
            SetupServer.RefuseIfRunning(dir, opts, "change its settings (they are read at start)");
            // Checked before anything is written: answers can only be applied to a complete set.
            List<string> missing = SetupServer.KmhMissing(dir);
            if (missing.Count is > 0 and < 4)
                throw new SetupAbort($"Colony Nexus settings are incomplete ({string.Join(", ", missing)} missing), so setup changed nothing. Run 'KMHServerAddon setup check', or start the server once to write the missing files.");
            var c = SetupChecks.ReadChoices(dir);
            SetupBackup.Backup(dir, io, "before-configure", opts, configsOnly: true);
            AskServerSettings(io, c, fresh: false);
            AskFeatureSettings(io, c);
            io.Title("Saving");
            SetupServer.WriteRwtConfigs(dir, c, io, fresh: false);
            bool generated = SetupServer.KmhGenerated(dir);
            if (generated) { SetupServer.WriteGlobalConsent(dir, c, io); SetupServer.ApplyKmhChoices(dir, c, io); }
            else
            {
                SetupServer.WritePreStart(dir, c, io);
                io.Warn("The server has not finished a first start, so the owner, economy and Discord answers are not saved yet: start it once, then run 'setup configure' again.");
            }
            io.Title("Checking");
            int problems = SetupChecks.Verify(dir, io, c, expectGenerated: generated);
            io.Say("Done. The new settings apply at the next start.");
            return problems == 0 ? 0 : 3;
        }
    }
}
