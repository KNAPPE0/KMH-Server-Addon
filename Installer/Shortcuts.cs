using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace ColonyNexusSetup
{
    // Per-user shortcuts only (no administrator rights): desktop, Start Menu, and the Startup folder for a start at logon.
    internal static class Shortcuts
    {
        // Tests point this at a scratch folder so they never touch the real desktop or Start Menu.
        private static string TestRoot => Environment.GetEnvironmentVariable("CN_SETUP_SHELL_ROOT");

        public static string DesktopDir => Folder(Environment.SpecialFolder.DesktopDirectory, "Desktop");
        public static string MenuDir => Path.Combine(Folder(Environment.SpecialFolder.Programs, "Programs"), "Colony Nexus");
        public static string StartupDir => Folder(Environment.SpecialFolder.Startup, "Startup");

        private static string Folder(Environment.SpecialFolder f, string test) =>
            string.IsNullOrEmpty(TestRoot) ? Environment.GetFolderPath(f) : Path.Combine(TestRoot, test);

        public static string SafeName(string name)
        {
            string s = new string((name ?? "").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c).ToArray()).Trim().TrimEnd('.');
            if (s.Length == 0) s = "Colony Nexus server";
            return s.Length > 60 ? s.Substring(0, 60).Trim() : s;
        }

        public sealed class State { public bool Desktop, Menu, Logon; }

        public static State Current(string dir)
        {
            return new State
            {
                Desktop = Find(DesktopDir, dir, false).Any(),
                Menu = Find(MenuDir, dir, false).Any(),
                Logon = Find(StartupDir, dir, false).Any(),
            };
        }

        // Each shortcut names the server; a second server with the same name gets its folder name added.
        public static void Apply(ServerInfo s, State want, Action<string> log)
        {
            string start = Path.Combine(s.Dir, ServerInfo.StartCmd);
            string icon = Path.Combine(s.Dir, ServerInfo.AddonExe);
            string label = Label(s);
            if (want.Logon && s.ServiceName != null && s.Service != ServiceState.None)
                throw new SetupFailed("This server runs as a Windows service, which already starts it with Windows. Remove the service first to start it at logon instead.");
            Set(DesktopDir, s.Dir, want.Desktop, label + " - start", start, "", s.Dir, icon, "Starts the Colony Nexus server in a window (Ctrl+C there saves and stops it).", log);
            Set(MenuDir, s.Dir, want.Menu, label + " - start", start, "", s.Dir, icon, "Starts the Colony Nexus server in a window (Ctrl+C there saves and stops it).", log);
            string manager = Path.Combine(s.Dir, ServerInfo.SetupExeName);
            if (want.Menu) EnsureSetupCopy(s.Dir);
            Set(MenuDir, s.Dir, want.Menu && File.Exists(manager), label + " - manage", manager, "--dir " + CommandLine.Quote(s.Dir), s.Dir, manager,
                "Update, repair, back up or restore this Colony Nexus server.", log, managerLink: true);
            Set(StartupDir, s.Dir, want.Logon, "Colony Nexus - " + label, start, "", s.Dir, icon, "Starts this Colony Nexus server when you log in to Windows.", log);
            if (Directory.Exists(MenuDir) && !Directory.EnumerateFileSystemEntries(MenuDir).Any()) try { Directory.Delete(MenuDir); } catch { }
        }

        public static void RemoveAll(string dir, Action<string> log)
        {
            foreach (string d in new[] { DesktopDir, MenuDir, StartupDir })
                foreach (string lnk in Find(d, dir, true)) { File.Delete(lnk); log?.Invoke("removed " + lnk); }
        }

        // A copy of this setup inside the server folder: what the Start Menu "manage" shortcut and a Windows service run.
        public static void EnsureSetupCopy(string dir)
        {
            string self = Assembly.GetExecutingAssembly().Location;
            string to = Path.Combine(dir, ServerInfo.SetupExeName);
            if (string.Equals(Path.GetFullPath(self), Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase)) return;
            if (File.Exists(to) && PreparedPackage.Sha256Of(to) == PreparedPackage.Sha256Of(self)) return;
            File.Copy(self, to, true);
        }

        private static string Label(ServerInfo s)
        {
            string label = SafeName(s.DisplayName);
            foreach (string d in new[] { DesktopDir, MenuDir, StartupDir })
            {
                if (!Directory.Exists(d)) continue;
                foreach (string lnk in Directory.GetFiles(d, "*.lnk"))
                {
                    string target = Target(lnk);
                    if (target == null || !Path.GetFileName(lnk).Contains(label)) continue;
                    string owner = Path.GetDirectoryName(target);
                    if (!string.Equals(owner, s.Dir, StringComparison.OrdinalIgnoreCase) && IsServerLink(target))
                        return label + " (" + SafeName(Path.GetFileName(s.Dir)) + ")";
                }
            }
            return label;
        }

        private static void Set(string folder, string dir, bool want, string name, string target, string args, string work, string icon, string description,
                                Action<string> log, bool managerLink = false)
        {
            string path = Path.Combine(folder, name + ".lnk");
            var existing = Find(folder, dir, true).Where(l => managerLink == IsManager(l)).ToList();
            if (!want)
            {
                foreach (string l in existing) { File.Delete(l); log?.Invoke("removed " + l); }
                return;
            }
            foreach (string l in existing.Where(l => !string.Equals(l, path, StringComparison.OrdinalIgnoreCase))) File.Delete(l);
            Directory.CreateDirectory(folder);
            Create(path, target, args, work, icon, description);
            log?.Invoke("shortcut " + path);
        }

        public static void Create(string path, string target, string args, string work, string icon, string description)
        {
            object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            object lnk = Call(shell, "CreateShortcut", path);
            SetProp(lnk, "TargetPath", target);
            SetProp(lnk, "Arguments", args ?? "");
            SetProp(lnk, "WorkingDirectory", work);
            SetProp(lnk, "Description", description);
            if (File.Exists(icon)) SetProp(lnk, "IconLocation", icon + ",0");
            Call(lnk, "Save");
        }

        public static string Target(string lnk)
        {
            try
            {
                object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                object l = Call(shell, "CreateShortcut", lnk);
                return l.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, l, null) as string;
            }
            catch { return null; }
        }

        private static string Arguments(string lnk)
        {
            try
            {
                object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                object l = Call(shell, "CreateShortcut", lnk);
                return l.GetType().InvokeMember("Arguments", BindingFlags.GetProperty, null, l, null) as string;
            }
            catch { return null; }
        }

        private static bool IsServerLink(string target) =>
            target != null && (target.EndsWith(ServerInfo.StartCmd, StringComparison.OrdinalIgnoreCase) || target.EndsWith(ServerInfo.SetupExeName, StringComparison.OrdinalIgnoreCase));

        private static bool IsManager(string lnk) => (Target(lnk) ?? "").EndsWith(ServerInfo.SetupExeName, StringComparison.OrdinalIgnoreCase);

        // Shortcuts in a folder that start or manage the server in this folder.
        private static IEnumerable<string> Find(string folder, string dir, bool all)
        {
            if (!Directory.Exists(folder)) yield break;
            foreach (string lnk in Directory.GetFiles(folder, "*.lnk"))
            {
                string t = Target(lnk);
                if (!IsServerLink(t)) continue;
                if (!string.Equals(Path.GetDirectoryName(t), dir, StringComparison.OrdinalIgnoreCase)) continue;
                yield return lnk;
                if (!all) yield break;
            }
        }

        public static IEnumerable<string> LogonServerFolders()
        {
            if (!Directory.Exists(StartupDir)) yield break;
            foreach (string lnk in Directory.GetFiles(StartupDir, "*.lnk"))
            {
                string t = Target(lnk);
                if (t != null && t.EndsWith(ServerInfo.StartCmd, StringComparison.OrdinalIgnoreCase)) yield return Path.GetDirectoryName(t);
            }
        }

        private static object Call(object o, string m, params object[] a) => o.GetType().InvokeMember(m, BindingFlags.InvokeMethod, null, o, a);
        private static void SetProp(object o, string p, object v) => o.GetType().InvokeMember(p, BindingFlags.SetProperty, null, o, new[] { v });
    }
}
