using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace ColonyNexusSetup
{
    // The servers this user manages: a plain list of folders, plus every server folder setup can find on its own.
    internal static class ServerRegistry
    {
        // Tests use their own list and default folder, never the owner's.
        public static string DataDir => Environment.GetEnvironmentVariable("CN_SETUP_DATA_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Colony Nexus", "Server Setup");
        private static string ListFile => Path.Combine(DataDir, "servers.txt");
        public static string DefaultRoot => Environment.GetEnvironmentVariable("CN_SETUP_DEFAULT_ROOT") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Colony Nexus Servers");

        public static List<string> Known()
        {
            try { return File.Exists(ListFile) ? File.ReadAllLines(ListFile).Where(l => l.Trim().Length > 0).Select(l => l.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : new List<string>(); }
            catch { return new List<string>(); }
        }

        public static void Remember(string dir)
        {
            dir = ServerInfo.Normalize(dir);
            var list = Known();
            if (list.Any(d => string.Equals(d, dir, StringComparison.OrdinalIgnoreCase))) return;
            list.Add(dir);
            Save(list);
        }

        public static void Forget(string dir)
        {
            dir = ServerInfo.Normalize(dir);
            Save(Known().Where(d => !string.Equals(d, dir, StringComparison.OrdinalIgnoreCase)).ToList());
        }

        private static void Save(List<string> list)
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllLines(ListFile, list);
        }

        // Known folders first, then the usual places, Colony Nexus services and logon shortcuts; only folders that hold a server.
        public static List<string> Detect(string extra = null)
        {
            var found = new List<string>();
            void Add(string d)
            {
                if (string.IsNullOrWhiteSpace(d)) return;
                try
                {
                    d = ServerInfo.Normalize(d);
                    if (found.Any(x => string.Equals(x, d, StringComparison.OrdinalIgnoreCase))) return;
                    if (File.Exists(Path.Combine(d, ServerInfo.AddonExe))) found.Add(d);
                }
                catch { }
            }
            foreach (string d in Known()) Add(d);
            Add(extra);
            Add(AppDomain.CurrentDomain.BaseDirectory);
            bool test = Environment.GetEnvironmentVariable("CN_SETUP_DATA_DIR") != null;
            foreach (string root in test ? new[] { DefaultRoot } : new[] { DefaultRoot, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) })
            {
                try { if (Directory.Exists(root)) foreach (string d in Directory.GetDirectories(root)) Add(d); }
                catch { }
            }
            if (test) { foreach (string d in Shortcuts.LogonServerFolders()) Add(d); return found; }
            Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ColonyNexusServer"));
            foreach (string d in ServiceFolders()) Add(d);
            foreach (string d in Shortcuts.LogonServerFolders()) Add(d);
            return found;
        }

        // Each Colony Nexus service names its server folder on its command line.
        public static IEnumerable<string> ServiceFolders()
        {
            var dirs = new List<string>();
            try
            {
                using (RegistryKey services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services"))
                    foreach (string n in services?.GetSubKeyNames() ?? new string[0])
                    {
                        if (!n.StartsWith("colony-nexus-", StringComparison.OrdinalIgnoreCase)) continue;
                        using (RegistryKey k = services.OpenSubKey(n))
                        {
                            string img = k?.GetValue("ImagePath") as string;
                            string dir = ArgAfter(img, "--dir");
                            if (dir != null) dirs.Add(dir);
                        }
                    }
            }
            catch { }
            return dirs;
        }

        internal static string ArgAfter(string commandLine, string key)
        {
            if (string.IsNullOrEmpty(commandLine)) return null;
            int i = commandLine.IndexOf(key + " ", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            string rest = commandLine.Substring(i + key.Length + 1).TrimStart();
            if (rest.StartsWith("\"")) { int e = rest.IndexOf('"', 1); return e > 0 ? rest.Substring(1, e - 1) : null; }
            int sp = rest.IndexOf(' ');
            return sp < 0 ? rest : rest.Substring(0, sp);
        }
    }
}
