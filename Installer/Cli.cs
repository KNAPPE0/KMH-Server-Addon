using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace ColonyNexusSetup
{
    // The same actions without the window, for scripted installs and the tests: "--cli <action> --dir <folder> ...".
    internal static class Cli
    {
        public static void Help()
        {
            Out.Line($"Colony Nexus Server Setup {Release.Version}" + (Release.Pinned ? $" (package {Release.PackageSha256.Substring(0, 12)}...)" : " (development build: give --package and --sha256)"));
            Out.Line("  (no options)                       open the setup window");
            Out.Line("  --dir <folder>                     open the window on that server");
            Out.Line("  --cli list                         the servers setup knows or finds, with their state");
            Out.Line("  --cli install --dir <folder>       new server in an empty folder, or update the server there");
            Out.Line("       [--package <zip>] [--package-url <url>] [--sha256 <hex>] [--answers <json>] [--rwt-zip <zip>] [--download] [--no-start-check]");
            Out.Line("       without --package, a verified package next to this setup is used before anything is downloaded;");
            Out.Line("       --download skips the files next to this setup (Colony Nexus and RimWorld Together) and downloads both");
            Out.Line("  --cli packages [--answers <json>]  the packages next to this setup, whether they verify, and which a new server would use");
            Out.Line("  --cli repair|backup|rollback|restore|configure --dir <folder> [--answers <json>] [--backup <name>]");
            Out.Line("  --cli shortcuts --dir <folder> [--desktop] [--menu] [--logon]   set exactly these shortcuts");
            Out.Line("  --cli service-start|service-stop --dir <folder>");
            Out.Line("  --console \"<command>\" --dir <folder>  type a command into a running service's server console");
            Out.Line("  --cli support-report --dir <folder> [--with-log]   the support report the window saves (secrets, addresses and ids removed)");
            Out.Line("  --cli docs --doc privacy|license|notices|security|help   print a document shipped with this setup");
            Out.Line("  --out <file>                       also write this output to a file");
        }

        public static int Run(Args a)
        {
            string action = a.Get("cli");
            string dir = a.Get("dir");
            Action<string> log = Out.Line;
            Dictionary<string, object> answers = Answers(a.Get("answers"));
            switch (action)
            {
                case "list":
                    foreach (string d in ServerRegistry.Detect(dir))
                    {
                        ServerInfo s = ServerInfo.Read(d);
                        Out.Line($"{s.DisplayName} | {s.Dir} | {s.Version} | {s.StatusText()}" + (s.ServiceName != null ? $" | service {s.ServiceName}" : ""));
                    }
                    return 0;
                case "install":
                case "update":
                {
                    if (action == "update" && !ServerInfo.Read(dir).HasProgram) throw new SetupFailed("No Colony Nexus server in that folder to update.");
                    var pkg = new PackageChoice { LocalZip = a.Get("package"), Url = a.Get("package-url"), Sha256 = a.Get("sha256"), RwtZip = a.Get("rwt-zip"), Download = a.Flag("download") };
                    long lastPct = -1;
                    int code = Operations.InstallOrUpdate(dir, pkg, answers, a.Flag("no-start-check"), log,
                        (got, total) => { if (total > 0) { long pct = got * 100 / total; if (pct / 10 != lastPct / 10) { lastPct = pct; log($"downloaded {pct}%"); } } },
                        CancellationToken.None);
                    log($"[setup] wizard exit {code}");
                    return code;
                }
                case "packages":
                {
                    log($"next to this setup: {PackageLocator.SetupDir.TrimEnd('\\')}");
                    var found = PackageLocator.Nearby(a.Get("sha256"));
                    foreach (FoundPackage f in found) log($"package {(f.Verified ? "verified" : "not usable")}: {f.Describe()}");
                    if (found.Count == 0) log($"package none: no {Release.PackageName} here");
                    log(found.Any(f => f.Verified) ? "colony nexus: uses the package next to this setup" : $"colony nexus: downloads {Release.PackageUrl ?? "(no address in this build)"}");
                    string rwt = Operations.ChooseRwt(Path.Combine(Path.GetTempPath(), "colony-nexus-none"), new PackageChoice(), answers, l => log("rwt " + l));
                    log(rwt != null ? "rimworld together: uses " + rwt : "rimworld together: downloaded by the wizard");
                    log($"rimworld together releases known: {string.Join(", ", RwtCatalog.All.Select(r => $"{r.Version} (RimWorld {r.RimWorld}{(r.Newest ? ", newest" : "")})"))}");
                    return 0;
                }
                case "repair":
                case "check":
                case "backup":
                case "rollback":
                case "restore":
                case "configure":
                {
                    var extra = new List<string>();
                    if (a.Has("backup")) extra.AddRange(new[] { "--backup", a.Get("backup") });
                    if (a.Has("rwt-zip")) extra.AddRange(new[] { "--rwt-zip", a.Get("rwt-zip") });
                    int code = Operations.RunExisting(dir, action == "repair" ? "check" : action, answers, extra, log);
                    log($"[setup] wizard exit {code}");
                    return code;
                }
                case "shortcuts":
                    Shortcuts.Apply(ServerInfo.Read(dir), new Shortcuts.State { Desktop = a.Flag("desktop"), Menu = a.Flag("menu"), Logon = a.Flag("logon") }, log);
                    if (a.Flag("desktop") || a.Flag("menu") || a.Flag("logon")) ServerRegistry.Remember(dir);
                    return 0;
                case "support-report":
                    if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) throw new SetupFailed("support-report needs --dir <the server folder>.");
                    foreach (string l in SupportReport.Build(ServerInfo.Read(dir), a.Flag("with-log")).Replace("\r\n", "\n").Split('\n')) Out.Line(l);
                    return 0;
                case "docs":
                {
                    string which = (a.Get("doc") ?? "").ToLowerInvariant();
                    var map = new Dictionary<string, Doc> { ["privacy"] = Doc.Privacy, ["license"] = Doc.License, ["notices"] = Doc.Notices, ["security"] = Doc.Security, ["help"] = Doc.Help };
                    if (!map.TryGetValue(which, out Doc d)) { Out.Line("--cli docs --doc privacy|license|notices|security|help"); return 2; }
                    Out.Line(Docs.Text(d) ?? "(missing from this build)");
                    return Docs.Text(d) == null ? 1 : 0;
                }
                case "service-start":
                    ServiceInstall.Start(Need(ServerInfo.Read(dir).ServiceName), log);
                    return 0;
                case "service-stop":
                    ServiceInstall.Stop(Need(ServerInfo.Read(dir).ServiceName), log);
                    return 0;
                default:
                    Help();
                    return 2;
            }
        }

        private static string Need(string service) => service ?? throw new SetupFailed("This server has no Windows service.");

        private static Dictionary<string, object> Answers(string file)
        {
            if (string.IsNullOrEmpty(file)) return new Dictionary<string, object>();
            var d = Json.Read(file);
            if (d == null) throw new SetupFailed($"Could not read the answers file {file}.");
            return d;
        }
    }
}
