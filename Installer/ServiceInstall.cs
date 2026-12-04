using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;

namespace ColonyNexusSetup
{
    // Installing and removing a server's Windows service: run elevated, only after the owner asked for it.
    internal static class ServiceInstall
    {
        public const int StopWaitSeconds = 120;

        public static string Install(string dir, string ownerSid, bool firewall, bool autoStart, Action<string> log)
        {
            ServerInfo s = ServerInfo.Read(dir);
            if (!s.HasServer) throw new SetupFailed("No set-up Colony Nexus server in this folder.");
            if (!s.SetupCapable) throw new SetupFailed($"This server runs Colony Nexus {s.Version}. Update it to {Release.Version} first.");
            if (s.Service != ServiceState.None) throw new SetupFailed($"This server already has the Windows service {s.ServiceName}.");
            if (s.RunningHere || s.PortsBusy) throw new SetupFailed("The server or another program is using its ports. Stop the server first.");
            if (Shortcuts.Current(s.Dir).Logon) throw new SetupFailed("This server starts at logon from a shortcut. Turn that off first, so it does not start twice.");
            string name = ServerInfo.MakeServiceName(s.DisplayName, s.Dir);
            Shortcuts.EnsureSetupCopy(s.Dir);
            string host = Path.Combine(s.Dir, ServerInfo.SetupExeName);
            string bin = CommandLine.Join(new[] { host, "--service-host", "--dir", s.Dir, "--name", name, "--owner-sid", ownerSid });
            string account = @"NT SERVICE\" + name;

            IntPtr scm = Native.OpenSCManager(null, null, Native.SC_MANAGER_CREATE_SERVICE | Native.SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) throw Win32("open the service manager (administrator rights are needed)");
            IntPtr svc = IntPtr.Zero;
            try
            {
                svc = Native.CreateService(scm, name, "Colony Nexus - " + s.DisplayName, Native.SERVICE_ALL_ACCESS, Native.SERVICE_WIN32_OWN_PROCESS,
                    autoStart ? Native.SERVICE_AUTO_START : Native.SERVICE_DEMAND_START, Native.SERVICE_ERROR_NORMAL, bin, null, IntPtr.Zero, null, account, null);
                if (svc == IntPtr.Zero) throw Win32("create the service");
                log($"created service {name} (account {account})");
                Native.SetDescription(svc, $"Colony Nexus server \"{s.DisplayName}\" in {s.Dir}. Stopping it saves the world first.");
                // Like the Linux unit: restart 15 s after a failure, up to five times in five minutes, then leave it stopped.
                Native.SetFailureActions(svc, 300, 15000, 5);
                Native.SetFailureActionsOnNonCrash(svc);
                Native.SetSidTypeUnrestricted(svc);
                Native.SetPreshutdownTimeout(svc, (uint)(StopWaitSeconds + 10) * 1000);
                if (autoStart) Native.SetDelayedAutoStart(svc);
                GrantOwner(svc, ownerSid);
                log("the account that installed it may start and stop it without administrator rights");
            }
            catch
            {
                if (svc != IntPtr.Zero) { Native.DeleteService(svc); Native.CloseServiceHandle(svc); svc = IntPtr.Zero; }
                throw;
            }
            finally
            {
                if (svc != IntPtr.Zero) Native.CloseServiceHandle(svc);
                Native.CloseServiceHandle(scm);
            }

            string sid = new NTAccount("NT SERVICE", name).Translate(typeof(SecurityIdentifier)).Value;
            GrantFolder(s.Dir, sid, log);
            log("gave the service account change rights on the server folder only");
            GrantCredentialFolders(s.Dir, sid, log);
            if (firewall)
            {
                Netsh($"advfirewall firewall add rule name=\"Colony Nexus - {name}\" dir=in action=allow program=\"{Path.Combine(s.Dir, ServerInfo.AddonExe)}\" enable=yes profile=any", log);
                log("added a Windows Firewall rule for this server's program");
            }
            File.WriteAllText(Path.Combine(s.Dir, ServerInfo.ServiceMarker), Json.Write(new System.Collections.Generic.Dictionary<string, object>
            {
                ["name"] = name, ["account"] = account, ["firewall_rule"] = firewall, ["auto_start"] = autoStart,
                ["owner_sid"] = ownerSid, ["installed_utc"] = DateTime.UtcNow.ToString("o"),
            }), new UTF8Encoding(false));
            return name;
        }

        public static void Remove(string dir, Action<string> log)
        {
            ServerInfo s = ServerInfo.Read(dir);
            if (s.ServiceName == null) throw new SetupFailed("This server has no Windows service from Colony Nexus setup.");
            string name = s.ServiceName;
            if (s.Service == ServiceState.Running || s.Service == ServiceState.Starting) Stop(name, log);
            string sid = null;
            try { sid = new NTAccount("NT SERVICE", name).Translate(typeof(SecurityIdentifier)).Value; } catch { }
            IntPtr scm = Native.OpenSCManager(null, null, Native.SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) throw Win32("open the service manager");
            try
            {
                IntPtr svc = Native.OpenService(scm, name, Native.DELETE | Native.SERVICE_QUERY_STATUS);
                if (svc != IntPtr.Zero)
                {
                    bool ok = Native.DeleteService(svc);
                    int err = Marshal.GetLastWin32Error();
                    Native.CloseServiceHandle(svc);
                    if (!ok && err != 1072) throw new SetupFailed("Could not remove the service: " + new Win32Exception(err).Message);
                    log($"removed service {name}");
                }
                else log($"service {name} was already gone");
            }
            finally { Native.CloseServiceHandle(scm); }
            if (sid != null)
            {
                try { Icacls(s.Dir, $"/remove:g *{sid} /T /C /Q", log); log("removed the service account's rights on the folder"); }
                catch (Exception ex) { log("could not remove the service account's folder rights: " + ex.Message); }
            }
            var marker = Json.Read(Path.Combine(s.Dir, ServerInfo.ServiceMarker));
            if (Json.Bool(marker, "firewall_rule") == true) Netsh($"advfirewall firewall delete rule name=\"Colony Nexus - {name}\"", log);
            File.Delete(Path.Combine(s.Dir, ServerInfo.ServiceMarker));
        }

        // Start and stop are allowed to the owner by the service's own permissions, so they need no elevation.
        public static void Start(string name, Action<string> log)
        {
            using (var sc = new ServiceController(name))
            {
                if (sc.Status == ServiceControllerStatus.Running) { log("already running"); return; }
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
                log("service running; the server needs about half a minute more to load");
            }
        }

        public static void Stop(string name, Action<string> log)
        {
            using (var sc = new ServiceController(name))
            {
                if (sc.Status == ServiceControllerStatus.Stopped) { log("already stopped"); return; }
                if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
                log("stopping (the server saves first)...");
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(StopWaitSeconds + 15));
                log("stopped");
            }
        }

        // SERVICE_QUERY_CONFIG|QUERY_STATUS|ENUMERATE_DEPENDENTS|START|STOP|PAUSE_CONTINUE|INTERROGATE|USER_DEFINED_CONTROL|READ_CONTROL
        private const int OwnerRights = 0x201FD;

        private static void GrantOwner(IntPtr svc, string ownerSid)
        {
            if (string.IsNullOrEmpty(ownerSid)) return;
            var sid = new SecurityIdentifier(ownerSid);
            Native.QueryServiceObjectSecurity(svc, 4, null, 0, out uint needed);
            var buf = new byte[needed];
            if (!Native.QueryServiceObjectSecurity(svc, 4, buf, needed, out needed)) throw Win32("read the service's permissions");
            var sd = new RawSecurityDescriptor(buf, 0);
            sd.DiscretionaryAcl.InsertAce(sd.DiscretionaryAcl.Count, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, OwnerRights, sid, false, null));
            var outBuf = new byte[sd.BinaryLength];
            sd.GetBinaryForm(outBuf, 0);
            if (!Native.SetServiceObjectSecurity(svc, 4, outBuf)) throw Win32("set the service's permissions");
        }

        // Inherited by everything in the folder; files that keep their own permissions (the Global signing key) get it explicitly.
        private static void GrantFolder(string dir, string sid, Action<string> log)
        {
            Icacls(dir, $"/grant *{sid}:(OI)(CI)M /C /Q", log);
            int explicitCount = 0;
            var pending = new System.Collections.Generic.Stack<string>();
            pending.Push(dir);
            while (pending.Count > 0)
            {
                string d = pending.Pop();
                foreach (string sub in Directory.GetDirectories(d))
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                    if (new DirectoryInfo(sub).GetAccessControl().AreAccessRulesProtected) { Icacls(sub, $"/grant *{sid}:(OI)(CI)M /C /Q", log); explicitCount++; }
                    pending.Push(sub);
                }
                foreach (string f in Directory.GetFiles(d))
                    if (new FileInfo(f).GetAccessControl().AreAccessRulesProtected) { Icacls(f, $"/grant *{sid}:M /C /Q", log); explicitCount++; }
            }
            if (explicitCount > 0) log($"{explicitCount} file(s) with their own permissions (such as the Global signing key) also opened to the service account");
        }

        // KmhDataPaths.IdentityDir and the folder of DiscordConfigFile: the server keeps these files to itself and the owner,
        // which needs the right to change permissions on a file setup rewrote as the owner.
        internal static readonly string[] CredentialFolders = { Path.Combine("KMH-Data", "Identity"), Path.Combine("KMH-Data", "Config", "Discord") };

        private static void GrantCredentialFolders(string dir, string sid, Action<string> log)
        {
            foreach (string rel in CredentialFolders)
            {
                string d = Path.Combine(dir, rel);
                Directory.CreateDirectory(d);
                if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) throw new SetupFailed($"{rel} is a link; not granting rights through it.");
                Icacls(d, $"/grant *{sid}:(OI)(CI)F /T /C /Q", log);
            }
            log("and full rights on its two credential folders, so the server can keep its key and Discord config to itself and you");
        }

        private static void Icacls(string dir, string args, Action<string> log) => Tool("icacls.exe", CommandLine.Quote(dir) + " " + args, log);
        private static void Netsh(string args, Action<string> log) => Tool("netsh.exe", args, log);

        private static void Tool(string exe, string args, Action<string> log)
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), exe);
            var psi = new ProcessStartInfo(path, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (Process p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0) throw new SetupFailed($"{exe} failed ({p.ExitCode}): {o.Trim()}");
            }
        }

        private static SetupFailed Win32(string what) => new SetupFailed($"Could not {what}: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
    }

    internal static class Native
    {
        public const uint SC_MANAGER_CONNECT = 0x1, SC_MANAGER_CREATE_SERVICE = 0x2;
        public const uint SERVICE_ALL_ACCESS = 0xF01FF, SERVICE_QUERY_STATUS = 0x4, DELETE = 0x10000;
        public const uint SERVICE_WIN32_OWN_PROCESS = 0x10, SERVICE_AUTO_START = 2, SERVICE_DEMAND_START = 3, SERVICE_ERROR_NORMAL = 1;

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern IntPtr OpenSCManager(string machine, string db, uint access);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateService(IntPtr scm, string name, string display, uint access, uint type, uint start, uint error, string bin,
                                                  string group, IntPtr tag, string deps, string account, string password);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern IntPtr OpenService(IntPtr scm, string name, uint access);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool DeleteService(IntPtr svc);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool CloseServiceHandle(IntPtr h);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool QueryServiceObjectSecurity(IntPtr svc, uint info, byte[] sd, uint size, out uint needed);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool SetServiceObjectSecurity(IntPtr svc, uint info, byte[] sd);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool ChangeServiceConfig2(IntPtr svc, uint level, IntPtr info);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct Description { public string Text; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FailureActions { public uint ResetPeriod; public string RebootMsg; public string Command; public uint Count; public IntPtr Actions; }
        [StructLayout(LayoutKind.Sequential)] private struct ScAction { public int Type; public uint Delay; }
        [StructLayout(LayoutKind.Sequential)] private struct Dword { public uint Value; }

        private static void Config<T>(IntPtr svc, uint level, T value)
        {
            IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(T)));
            try
            {
                Marshal.StructureToPtr(value, p, false);
                if (!ChangeServiceConfig2(svc, level, p)) throw new SetupFailed($"Could not configure the service (setting {level}): {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            }
            finally { Marshal.DestroyStructure(p, typeof(T)); Marshal.FreeHGlobal(p); }
        }

        public static void SetDescription(IntPtr svc, string text) => Config(svc, 1, new Description { Text = text });
        public static void SetDelayedAutoStart(IntPtr svc) => Config(svc, 3, new Dword { Value = 1 });
        public static void SetFailureActionsOnNonCrash(IntPtr svc) => Config(svc, 4, new Dword { Value = 1 });
        public static void SetSidTypeUnrestricted(IntPtr svc) => Config(svc, 5, new Dword { Value = 1 });
        public static void SetPreshutdownTimeout(IntPtr svc, uint ms) => Config(svc, 7, new Dword { Value = ms });

        public static void SetFailureActions(IntPtr svc, uint resetSeconds, uint delayMs, int restarts)
        {
            int size = Marshal.SizeOf(typeof(ScAction));
            IntPtr arr = Marshal.AllocHGlobal(size * (restarts + 1));
            try
            {
                for (int i = 0; i <= restarts; i++)
                    Marshal.StructureToPtr(new ScAction { Type = i < restarts ? 1 : 0, Delay = i < restarts ? delayMs : 0 }, arr + i * size, false);
                Config(svc, 2, new FailureActions { ResetPeriod = resetSeconds, Count = (uint)(restarts + 1), Actions = arr });
            }
            finally { Marshal.FreeHGlobal(arr); }
        }
    }
}
