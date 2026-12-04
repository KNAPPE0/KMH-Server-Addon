using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using System.Threading;

namespace ColonyNexusSetup
{
    internal sealed class PackageChoice
    {
        public string LocalZip, Url, Sha256, RwtZip;
        public bool Download;       // the owner chose to download: files next to this setup are not used
        public bool RwtAuto = true; // a new server may take a RimWorld Together zip next to this setup
        public PackageChoice WithFile(string zip) => new PackageChoice { LocalZip = zip, Sha256 = Sha256, RwtZip = RwtZip, RwtAuto = RwtAuto };
        // Trying again looks next to this setup first, where the owner may just have put the package.
        public PackageChoice Again() => new PackageChoice { LocalZip = LocalZip, Url = Url, Sha256 = Sha256, RwtZip = RwtZip, RwtAuto = RwtAuto };
    }

    // Every action, shared by the window and the command line; each one ends in the verified wizard.
    internal static class Operations
    {
        public static bool Ok(int wizardCode) => wizardCode == 0 || wizardCode == 3;

        public static string CheckNewFolder(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return "Choose a folder for the server.";
            string full;
            try { full = ServerInfo.Normalize(dir); } catch { return "That is not a valid folder path."; }
            foreach (var f in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.Windows })
            {
                string sys = Environment.GetFolderPath(f);
                if (!string.IsNullOrEmpty(sys) && full.StartsWith(sys, StringComparison.OrdinalIgnoreCase))
                    return "A server writes its world and settings into its own folder, which Program Files and Windows do not allow. Choose a folder in your user profile or on a data drive.";
            }
            if (Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).Any() && !HoldsServer(full))
                return "That folder is not empty and holds no server. Choose an empty or new folder, or an existing server's folder to update it.";
            return null;
        }

        public static bool HoldsServer(string dir) =>
            new[] { ServerInfo.AddonExe, "RTServer.exe", "Configs", "KMH-Data", "KMH-Data-Backups", ServerInfo.Journal }.Any(n => File.Exists(Path.Combine(dir, n)) || Directory.Exists(Path.Combine(dir, n)));

        // A new server in an empty folder, an update of an existing one, or finishing one that stopped part-way.
        public static int InstallOrUpdate(string dir, PackageChoice pkg, Dictionary<string, object> answers, bool noStartCheck,
                                          Action<string> log, Action<long, long> progress, CancellationToken ct)
        {
            string problem = CheckNewFolder(dir);
            if (problem != null) throw new SetupFailed(problem);
            dir = ServerInfo.Normalize(dir);
            pkg = pkg ?? new PackageChoice();
            ServerInfo s = ServerInfo.Read(dir);
            if (s.RunningHere) throw new SetupFailed("This server is running in a window. Stop it there first (press Ctrl+C in its window; it saves), then try again.");
            string rwtZip = ChooseRwt(dir, pkg, answers, log);
            int code;
            // The package is had and checked before a running service is stopped, so a failed download leaves it running.
            using (PreparedPackage p = Obtain(pkg, log, progress, ct))
            {
                log($"package: Colony Nexus {p.Version}");
                string service = s.ServiceName;
                bool restartService = false;
                try
                {
                    if (s.Service == ServiceState.Running || s.Service == ServiceState.Starting)
                    {
                        log("the server runs as a Windows service: stopping it for the update (it saves first)");
                        ServiceInstall.Stop(service, log);
                        restartService = true;
                    }
                    // Only a package that passed its checksum creates the server folder.
                    Directory.CreateDirectory(dir);
                    string staging = p.Stage(dir);
                    try
                    {
                        var extra = new List<string> { "--package", p.ZipPath, "--sha256", p.Sha256 };
                        if (!string.IsNullOrEmpty(rwtZip)) extra.AddRange(new[] { "--rwt-zip", rwtZip });
                        if (noStartCheck) extra.Add("--no-start-check");
                        code = Wizard.Run(Path.Combine(staging, ServerInfo.AddonExe), dir, "install", answers, extra, log);
                        if (!Ok(code)) RollBackUnfinished(Path.Combine(staging, ServerInfo.AddonExe), dir, log);
                    }
                    finally { PreparedPackage.Unstage(staging); }
                    s = ServerInfo.Read(dir);
                    if (Ok(code))
                    {
                        ServerRegistry.Remember(dir);
                        if (s.Service != ServiceState.None) Shortcuts.EnsureSetupCopy(dir);
                    }
                }
                finally
                {
                    // Never back into a server whose program files are half old, half new.
                    if (restartService && ServerInfo.Read(dir).UpdateIncomplete)
                        log("[fail] The Windows service was left stopped: the update did not finish and could not be undone, so the server's program files are mixed. " +
                            "Open setup and choose \"Finish the update\" (Update) or \"Undo the last update\"; then start it.");
                    else if (restartService)
                    {
                        log("starting the Windows service again");
                        try { ServiceInstall.Start(service, log); } catch (Exception ex) { log("[warn] the service did not start: " + ex.Message); }
                    }
                }
            }
            return code;
        }

        // An update that failed while replacing program files leaves old and new files mixed (its marker says unfinished).
        // The wizard's own rollback, from the same package, puts the replaced files back; the world and settings were not touched.
        private static void RollBackUnfinished(string exe, string dir, Action<string> log)
        {
            if (!ServerInfo.Read(dir).UpdateIncomplete) return;
            log("The update stopped while replacing program files; putting the previous ones back (the world, players and settings were not touched).");
            var answers = new Dictionary<string, object>();
            Section(answers, "rollback")["confirm"] = true;
            Section(answers, "rollback")["data"] = false;
            int rc;
            try { rc = Wizard.Run(exe, dir, "rollback", answers, null, log); }
            catch (Exception ex) { log("[fail] The rollback could not run: " + ex.Message); return; }
            ServerInfo after = ServerInfo.Read(dir);
            log(Ok(rc) && !after.UpdateIncomplete
                ? $"[ok] The server is back to Colony Nexus {after.Version}, as before the update; nothing of the failed update is left in use."
                : "[fail] The rollback did not finish; the server's program files are mixed. Run \"Undo the last update\" again, or Update with the same package.");
        }

        // A verified package next to this setup comes first; downloading is the fallback.
        public static PreparedPackage Obtain(PackageChoice pkg, Action<string> log, Action<long, long> progress, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(pkg.LocalZip) && !pkg.Download)
            {
                List<FoundPackage> near = PackageLocator.Nearby(pkg.Sha256);
                foreach (FoundPackage n in near.Where(n => !n.Verified)) log($"[info] next to this setup, not used: {n.Describe()}");
                FoundPackage good = near.FirstOrDefault(n => n.Verified);
                if (good != null)
                {
                    log($"Found the Colony Nexus {Release.Version} package next to this setup and its checksum matches, so nothing is downloaded.");
                    return PreparedPackage.Prepare(good.Path, null, pkg.Sha256, log, progress, ct);
                }
                log($"No verified Colony Nexus {Release.Version} package next to this setup ({PackageLocator.SetupDir.TrimEnd('\\')}), so it is downloaded.");
            }
            return PreparedPackage.Prepare(pkg.LocalZip, pkg.Url, pkg.Sha256, log, progress, ct);
        }

        // A new server takes a RimWorld Together zip next to this setup only when it is the release the answers ask for.
        public static string ChooseRwt(string dir, PackageChoice pkg, Dictionary<string, object> answers, Action<string> log)
        {
            if (!string.IsNullOrEmpty(pkg.RwtZip)) { log($"RimWorld Together server: {pkg.RwtZip}"); return pkg.RwtZip; }
            if (!pkg.RwtAuto || pkg.Download || File.Exists(Path.Combine(dir, "RTServer.exe"))) return null;
            string near = PackageLocator.NearbyRwt();
            if (near == null) return null;
            RwtCheck c = RwtCatalog.Check(near);
            string rw = answers != null && answers.TryGetValue("rimworld", out object o) && o is string v ? v : "1.7";
            string want = answers != null && answers.TryGetValue("rwt_version", out object w) && w is string wv && wv.Length > 0 ? wv : RwtCatalog.NewestFor(rw)?.Version;
            if (c.Known && c.Release.RimWorld == rw && string.Equals(c.Release.Version, want, StringComparison.OrdinalIgnoreCase))
            {
                log($"RimWorld Together server: {near} ({c.Describe()}), so it is not downloaded");
                return near;
            }
            log($"[info] next to this setup, not used: {c.Describe()}" + (c.Known ? $"; this server needs RimWorld Together {want} for RimWorld {rw}" : ""));
            return null;
        }

        // check/repair, backup, restore, rollback and configure, run by the server's own (1.4.0 or newer) program.
        public static int RunExisting(string dir, string mode, Dictionary<string, object> answers, IEnumerable<string> extra, Action<string> log)
        {
            ServerInfo s = ServerInfo.Read(dir);
            if (!s.HasProgram) throw new SetupFailed("No Colony Nexus server in this folder.");
            if (!s.SetupCapable) throw new SetupFailed($"This server runs Colony Nexus {s.Version}, which has no setup. Update it to {Release.Version} first.");
            if (s.RunningHere && mode != "backup") throw new SetupFailed("This server is running in a window. Stop it there first (press Ctrl+C in its window; it saves), then try again.");
            bool restartService = false;
            if ((s.Service == ServiceState.Running || s.Service == ServiceState.Starting) && mode != "backup")
            {
                log("the server runs as a Windows service: stopping it first (it saves first)");
                ServiceInstall.Stop(s.ServiceName, log);
                restartService = true;
            }
            int code;
            try { code = Wizard.Run(Path.Combine(s.Dir, ServerInfo.AddonExe), s.Dir, mode, answers, extra, log); }
            finally
            {
                if (restartService)
                {
                    log("starting the Windows service again");
                    try { ServiceInstall.Start(s.ServiceName, log); } catch (Exception ex) { log("[warn] the service did not start: " + ex.Message); }
                }
            }
            return code;
        }

        public static Dictionary<string, object> Section(Dictionary<string, object> answers, string name)
        {
            if (!(answers.TryGetValue(name, out object o) && o is Dictionary<string, object> d)) answers[name] = d = new Dictionary<string, object>();
            return d;
        }

        // Runs this program elevated for one service action; the only place setup asks for administrator rights.
        public static bool Elevated(string action, string dir, IEnumerable<string> extra, Action<string> log)
        {
            string result = Path.Combine(Path.GetTempPath(), "colony-nexus-admin-" + Guid.NewGuid().ToString("N") + ".txt");
            var args = new List<string> { "--admin", action, "--dir", dir, "--owner-sid", WindowsIdentity.GetCurrent().User?.Value ?? "", "--result", result };
            if (extra != null) args.AddRange(extra);
            var psi = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, CommandLine.Join(args)) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            try
            {
                using (Process p = Process.Start(psi)) p.WaitForExit();
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                log("Windows did not give administrator permission, so nothing was changed.");
                return false;
            }
            try
            {
                if (!File.Exists(result)) { log("The administrator step ended without a result; nothing is known to have changed."); return false; }
                string[] lines = File.ReadAllLines(result);
                foreach (string l in lines.Skip(1)) log(l);
                return lines.Length > 0 && lines[0] == "ok";
            }
            finally { try { File.Delete(result); } catch { } }
        }
    }

    // The elevated half: "--admin service-install|service-remove --dir D --owner-sid S --result F".
    internal static class AdminActions
    {
        public static int Run(Args a)
        {
            var lines = new List<string>();
            void Log(string l) { lines.Add(l); Out.Line(l); }
            bool ok = false;
            try
            {
                string dir = a.Get("dir");
                switch (a.Get("admin"))
                {
                    case "service-install":
                        string name = ServiceInstall.Install(dir, a.Get("owner-sid"), a.Flag("firewall"), !a.Flag("manual-start"), Log);
                        if (a.Flag("start")) ServiceInstall.Start(name, Log);
                        ok = true;
                        break;
                    case "service-remove":
                        ServiceInstall.Remove(dir, Log);
                        ok = true;
                        break;
                    default:
                        Log("unknown administrator action");
                        break;
                }
            }
            catch (Exception ex) { Log("[fail] " + ex.Message); }
            string result = a.Get("result");
            if (!string.IsNullOrEmpty(result))
                try { File.WriteAllLines(result, new[] { ok ? "ok" : "fail" }.Concat(lines)); } catch { }
            return ok ? 0 : 1;
        }
    }
}
