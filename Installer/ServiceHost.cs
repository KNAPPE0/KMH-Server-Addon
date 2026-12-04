using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ColonyNexusSetup
{
    // The Windows service: Windows starts this, this starts the server, and a stop ends the launcher so the server saves.
    internal static class ServiceHost
    {
        private delegate void ServiceMainFn(int argc, IntPtr argv);
        private delegate int HandlerFn(int control, int eventType, IntPtr eventData, IntPtr context);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct TableEntry { public string Name; public ServiceMainFn Main; }
        [StructLayout(LayoutKind.Sequential)] private struct Status { public int Type, State, Accepted, Win32Exit, SpecificExit, CheckPoint, WaitHint; }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool StartServiceCtrlDispatcher(TableEntry[] table);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr RegisterServiceCtrlHandlerEx(string name, HandlerFn handler, IntPtr context);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SetServiceStatus(IntPtr handle, ref Status status);

        private const int Stopped = 1, StartPending = 2, StopPending = 3, Running = 4;
        private const int AcceptStop = 0x1, AcceptShutdown = 0x4, AcceptPreshutdown = 0x100;

        private static string _dir, _name, _ownerSid;
        private static IntPtr _handle;
        private static Status _status;
        private static HostCore _core;
        private static int _stopping;
        private static readonly object Gate = new object();
        private static ServiceMainFn _mainKeep;
        private static HandlerFn _handlerKeep;

        public static int RunAsService(string dir, string name, string ownerSid)
        {
            _dir = ServerInfo.Normalize(dir);
            _name = name;
            _ownerSid = ownerSid;
            _mainKeep = ServiceMain;
            _handlerKeep = Handler;
            var table = new[] { new TableEntry { Name = name, Main = _mainKeep }, new TableEntry() };
            return StartServiceCtrlDispatcher(table) ? 0 : Marshal.GetLastWin32Error();
        }

        private static void ServiceMain(int argc, IntPtr argv)
        {
            _handle = RegisterServiceCtrlHandlerEx(_name, _handlerKeep, IntPtr.Zero);
            Report(StartPending, 0, 0, 30000);
            _core = new HostCore(_dir, _name, _ownerSid);
            try { _core.Start(); }
            catch (UpdateUnfinished)
            {
                // A clean stop: reported as a failure, Windows' recovery would start it again every 15 s, even after the
                // owner has finished the update and stopped it on purpose.
                _core.Log.Line("not started; Windows does not retry it until the update is finished or undone");
                Report(Stopped, 0, 0, 0);
                return;
            }
            catch (Exception ex)
            {
                _core.Log.Line("could not start the server: " + ex.Message);
                Report(Stopped, 1066, 2, 0);
                return;
            }
            Report(Running, 0, 0, 0);
            _core.Finished.WaitOne();
            // A failure (not a stop) is reported as one, so Windows' recovery actions restart the service.
            Report(Stopped, _core.Failed ? 1066 : 0, _core.Failed ? _core.FailureCode : 0, 0);
        }

        private static int Handler(int control, int eventType, IntPtr eventData, IntPtr context)
        {
            switch (control)
            {
                case 1: case 5: case 0xF:
                    if (Interlocked.Exchange(ref _stopping, 1) == 0)
                    {
                        Report(StopPending, 0, 0, 20000);
                        new Thread(() => _core.Stop(() => Report(StopPending, 0, 0, 20000), control == 0xF ? "Windows is shutting down" : "stop requested")) { IsBackground = true }.Start();
                    }
                    return 0;
                case 4:
                    lock (Gate) SetServiceStatus(_handle, ref _status);
                    return 0;
                default:
                    return 120;
            }
        }

        private static void Report(int state, int win32Exit, int specificExit, int waitHint)
        {
            lock (Gate)
            {
                _status.Type = 0x10;
                _status.State = state;
                _status.Accepted = state == Running ? AcceptStop | AcceptShutdown | AcceptPreshutdown : 0;
                _status.Win32Exit = win32Exit;
                _status.SpecificExit = specificExit;
                _status.CheckPoint = state == StartPending || state == StopPending ? _status.CheckPoint + 1 : 0;
                _status.WaitHint = waitHint;
                if (_handle != IntPtr.Zero) SetServiceStatus(_handle, ref _status);
            }
        }

        // The same host without Windows' service manager: what the tests drive, stopped by creating the stop file.
        public static int RunInConsole(string dir, string stopFile)
        {
            var core = new HostCore(ServerInfo.Normalize(dir), null, WindowsIdentity.GetCurrent().User?.Value) { Echo = true };
            core.Start();
            while (!core.Finished.WaitOne(500))
            {
                if (!string.IsNullOrEmpty(stopFile) && File.Exists(stopFile))
                {
                    File.Delete(stopFile);
                    core.Stop(() => { }, "stop file");
                }
            }
            Out.Line(core.Failed ? $"[host] the server failed (code {core.FailureCode}); a service would be restarted by Windows" : "[host] stopped");
            return core.Failed ? 3 : 0;
        }

        public static string PipeName(string dir)
        {
            ServerInfo s = ServerInfo.Read(dir);
            return "colony-nexus-console-" + (s.ServiceName ?? ServerInfo.MakeServiceName(s.DisplayName, s.Dir));
        }
    }

    internal sealed class HostLog
    {
        private readonly string _path;
        private readonly bool _echo;
        public HostLog(string path, bool echo) { _path = path; _echo = echo; }

        public void Line(string s)
        {
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {s}";
            lock (this)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path));
                    if (File.Exists(_path) && new FileInfo(_path).Length > 1024 * 1024) File.Copy(_path, _path + ".1", true);
                    if (File.Exists(_path + ".1") && File.Exists(_path) && new FileInfo(_path).Length > 1024 * 1024) File.Delete(_path);
                    File.AppendAllText(_path, line + Environment.NewLine);
                }
                catch { }
            }
            if (_echo) Out.Line("[host] " + s);
        }
    }

    internal sealed class HostCore
    {
        public const int RestartCode = 42;
        private const long ConsoleCap = 20L * 1024 * 1024;

        public readonly ManualResetEvent Finished = new ManualResetEvent(false);
        public bool Failed;
        public int FailureCode;
        public bool Echo { get; set; }
        public HostLog Log { get; }

        private readonly string _dir, _pipeName, _pipeOwner;
        private readonly object _io = new object();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private Process _launcher;
        private volatile bool _stopping;
        private StreamWriter _console, _stdin;
        private int _openStreams;

        public HostCore(string dir, string serviceName, string pipeOwnerSid)
        {
            _dir = dir;
            _pipeOwner = pipeOwnerSid;
            _pipeName = serviceName != null ? "colony-nexus-console-" + serviceName : ServiceHost.PipeName(dir);
            Log = new HostLog(Path.Combine(dir, "Logs", "service-host.log"), false);
        }

        private string ConsolePath => Path.Combine(_dir, "Logs", "service-console.log");

        public void Start()
        {
            // An update that did not finish leaves old and new program files mixed: refused until it is finished or undone.
            if (ServerInfo.Read(_dir).UpdateIncomplete)
            {
                const string why = "An update of this server did not finish, so its program files are mixed. Open Colony Nexus Server Setup and choose \"Finish the update\" or \"Undo the last update\". The server was not started.";
                Log.Line(why);
                if (Echo) Out.Line("[host] " + why);
                throw new UpdateUnfinished(why);
            }
            Log.Line($"starting the server in {_dir}");
            if (Echo) Out.Line($"[host] starting the server in {_dir}");
            OpenConsole();
            StartLauncher();
            new Thread(Watch) { IsBackground = true, Name = "watch" }.Start();
            new Thread(PipeLoop) { IsBackground = true, Name = "console pipe" }.Start();
        }

        private void StartLauncher()
        {
            string exe = Path.Combine(_dir, ServerInfo.AddonExe);
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = _dir,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            // The server's own restart then exits 42 for this host to restart it, instead of starting a copy outside the service.
            psi.EnvironmentVariables["KMH_SUPERVISED"] = "1";
            // Files the server limits to its own account (keys, the Discord config, their backup copies) stay the owner's too.
            if (!string.IsNullOrEmpty(_pipeOwner)) psi.EnvironmentVariables["KMH_SERVICE_OWNER_SID"] = _pipeOwner;
            var p = new Process { StartInfo = psi };
            p.OutputDataReceived += (s, e) => { if (e.Data != null) Console(e.Data); else Closed(); };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) Console(e.Data); else Closed(); };
            p.Start();
            Interlocked.Add(ref _openStreams, 2);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            // Process.StandardInput writes a UTF-8 byte-order mark before the first command, which the server then cannot read.
            lock (_io) _stdin = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
            _launcher = p;
            Log.Line($"server started (launcher process {p.Id})");
        }

        private void Watch()
        {
            while (true)
            {
                Process p = _launcher;
                p.WaitForExit();
                int code = p.ExitCode;
                if (_stopping) return;
                // A launcher that died first leaves the server saving: wait for it before anything starts again.
                WaitForServers(Children(p.Id), 110, null);
                if (code == RestartCode)
                {
                    Log.Line("the server asked for a restart (kmh restart); starting it again in 5 seconds");
                    if (_cts.Token.WaitHandle.WaitOne(5000) || _stopping) return;
                    try { StartLauncher(); continue; }
                    catch (Exception ex) { Log.Line("could not start the server again: " + ex.Message); code = 1; }
                }
                Log.Line($"the server stopped by itself (exit code {code})");
                Failed = true;
                FailureCode = code == 0 ? 1 : code;
                Finish();
                return;
            }
        }

        public void Stop(Action stillWorking, string why)
        {
            if (_stopping) return;
            _stopping = true;
            Process p = _launcher;
            List<int> servers = Children(p.Id);
            Log.Line($"{why}: ending the launcher so the server saves and stops ({servers.Count} server process)");
            try { if (!p.HasExited) p.Kill(); } catch { }
            bool clean = WaitForServers(servers, ServiceInstall.StopWaitSeconds - 5, stillWorking);
            Log.Line(clean ? "the server saved and stopped" : "the server did not stop in time and was ended");
            Finish();
        }

        // True when every server process ended on its own; one still running at the deadline is ended.
        private bool WaitForServers(List<int> pids, int seconds, Action stillWorking)
        {
            bool clean = true;
            DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
            foreach (int pid in pids)
            {
                Process child;
                try { child = Process.GetProcessById(pid); } catch { continue; }
                using (child)
                {
                    while (!child.WaitForExit(2000))
                    {
                        stillWorking?.Invoke();
                        if (DateTime.UtcNow > deadline) { try { child.Kill(); } catch { } clean = false; break; }
                    }
                }
            }
            return clean;
        }

        private void Finish()
        {
            _cts.Cancel();
            for (int i = 0; i < 50 && Volatile.Read(ref _openStreams) > 0; i++) Thread.Sleep(100);
            lock (_io) { try { _console?.Dispose(); } catch { } _console = null; }
            Finished.Set();
        }

        private void Closed() => Interlocked.Decrement(ref _openStreams);

        private void OpenConsole()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConsolePath));
            _console = new StreamWriter(new FileStream(ConsolePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
        }

        private void Console(string line)
        {
            lock (_io)
            {
                if (_console == null) return;
                try
                {
                    if (_console.BaseStream.Length > ConsoleCap)
                    {
                        _console.Dispose();
                        File.Copy(ConsolePath, ConsolePath + ".1", true);
                        File.WriteAllText(ConsolePath, "");
                        OpenConsole();
                    }
                    _console.WriteLine($"{DateTime.Now:HH:mm:ss} {line}");
                }
                catch { }
            }
            if (Echo) Out.Line(line);
        }

        public bool Send(string command)
        {
            lock (_io)
            {
                try
                {
                    _stdin.WriteLine(command);
                    _console?.WriteLine($"{DateTime.Now:HH:mm:ss} > {command}");
                    return true;
                }
                catch { return false; }
            }
        }

        // Console commands for a running service, from the owner and administrators only.
        private void PipeLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    using (var server = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, PipeAccess()))
                    {
                        try { server.WaitForConnectionAsync(_cts.Token).Wait(); }
                        catch (AggregateException) { return; }
                        var buf = new byte[4096];
                        var text = new StringBuilder();
                        int n;
                        while (text.Length < 4096 && (n = server.Read(buf, 0, buf.Length)) > 0) text.Append(Encoding.UTF8.GetString(buf, 0, n));
                        foreach (string raw in text.ToString().Split('\n'))
                        {
                            string cmd = raw.Trim();
                            if (cmd.Length == 0 || cmd.Length > 1000) continue;
                            Log.Line("console command: " + (cmd.Length > 60 ? cmd.Substring(0, 60) + "..." : cmd));
                            Send(cmd);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Line("console pipe: " + ex.Message);
                    if (_cts.Token.WaitHandle.WaitOne(5000)) return;
                }
            }
        }

        private PipeSecurity PipeAccess()
        {
            var ps = new PipeSecurity();
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            ps.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
            if (!string.IsNullOrEmpty(_pipeOwner)) ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(_pipeOwner), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            return ps;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public int Size, Usage, ProcessId;
            public IntPtr HeapId;
            public int ModuleId, Threads, ParentProcessId, PriorityBase, Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snap, ref ProcessEntry e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snap, ref ProcessEntry e);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

        // The launcher re-executes itself: the server is its KMHServerAddon child.
        public static List<int> Children(int parent)
        {
            var list = new List<int>();
            IntPtr snap = CreateToolhelp32Snapshot(2, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return list;
            try
            {
                var e = new ProcessEntry { Size = Marshal.SizeOf(typeof(ProcessEntry)) };
                for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                    if (e.ParentProcessId == parent && string.Equals(e.ExeFile, ServerInfo.AddonExe, StringComparison.OrdinalIgnoreCase)) list.Add(e.ProcessId);
            }
            finally { CloseHandle(snap); }
            return list;
        }
    }

    // Types one command into a running service's server console and shows what the server printed after it.
    internal static class ConsoleClient
    {
        public static int Run(string dir, string command) => Send(dir, command, Out.Line) ? 0 : 1;

        public static bool Send(string dir, string command, Action<string> show)
        {
            string console = Path.Combine(ServerInfo.Normalize(dir), "Logs", "service-console.log");
            long from = File.Exists(console) ? new FileInfo(console).Length : 0;
            try
            {
                using (var c = new NamedPipeClientStream(".", ServiceHost.PipeName(dir), PipeDirection.Out))
                {
                    c.Connect(3000);
                    byte[] b = Encoding.UTF8.GetBytes(command.Trim() + "\n");
                    c.Write(b, 0, b.Length);
                    c.Flush();
                }
            }
            catch (Exception ex) when (ex is TimeoutException || ex is IOException || ex is UnauthorizedAccessException)
            {
                show("This server is not running as a service, or its console is not open to this account: " + ex.Message);
                return false;
            }
            Thread.Sleep(2500);
            try
            {
                using (var f = new FileStream(console, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (f.Length < from) from = 0;
                    f.Seek(from, SeekOrigin.Begin);
                    using (var r = new StreamReader(f)) { string l; while ((l = r.ReadLine()) != null) show(l); }
                }
            }
            catch { }
            return true;
        }
    }
}
