using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Loader;

namespace KMHServerAddon
{
    // Must stay framework-dependent: MonoMod needs to find clrjit, which a self-contained build hides.
    internal static class Bootstrap
    {
        private const string ReExecMarker = "KMH_REEXEC";

        // One payload per generation; the "old" generation runs in this launcher itself rather than from a payload.
        private const string PayloadNew = "KMHAddon.RTShared.dll";    // 26.6.x, GameServer.dll
        private const string PayloadRt  = "KMHAddon.RTServer.dll";    // 26.7.x, RTServer.dll

        public static int Main(string[] args)
        {
            // Before RWT is looked for: setup also has to run in a folder that has no RWT server yet.
            if (args.Length > 0 && string.Equals(args[0], "setup", StringComparison.OrdinalIgnoreCase))
                return Setup.SetupMain.Run(args[1..]);

            if (Environment.GetEnvironmentVariable(ReExecMarker) != "1")
            {
                StartInProgramFolderIfStray();
                return ReExecWithR2RDisabled(args);
            }

            Maintenance.KmhParentWatch.Start(Environment.GetEnvironmentVariable(Maintenance.KmhParentWatch.ParentVar), LauncherGone);

            string dir = AppContext.BaseDirectory;
            string cache = Path.Combine(dir, ".rwt-runtime");

            AssemblyLoadContext.Default.Resolving += (ctx, name) =>
            {
                try
                {
                    foreach (string root in new[] { dir, cache })
                    {
                        string p = Path.Combine(root, name.Name + ".dll");
                        if (File.Exists(p)) return ctx.LoadFromAssemblyPath(p);
                    }
                    return null;
                }
                catch { return null; }
            };

            RwtDiscovery.Result found = RwtDiscovery.Locate(dir, cache);
            if (Environment.GetEnvironmentVariable("KMH_DEBUG_DISCOVERY") == "1") PrintDiscovery(found);

            // Loose DLLs are usable as-is; a bundled server has to be extracted first.
            if (!found.LooseLayout && found.SelectedExe != null)
            {
                try
                {
                    int n = SingleFileBundle.Extract(found.SelectedExe, cache, found.Fingerprint, found.ServerDll);
                    Console.WriteLine($"{Constants.LogPrefix} Loaded RimWorld Together from "
                                    + $"{Path.GetFileName(found.SelectedExe)} ({n} assemblies, {found.ServerDll}).");
                }
                catch (Exception ex)
                {
                    found.LoadFailure = $"could not read RWT out of {Path.GetFileName(found.SelectedExe)}: {ex.Message}";
                    Console.Error.WriteLine($"{Constants.LogPrefix} {found.LoadFailure}");
                }
            }

            if (found.SelectedExe != null && found.LoadFailure == null)
            {
                string bad = RwtDiscovery.VerifyAssemblyIdentity(dir, cache, found.ServerDll);
                if (bad != null) found.LoadFailure = bad;
            }

            if (found.Generation == null)
                found.Generation = RwtDiscovery.DetectGeneration(dir, cache, found.ServerDll);

            // Not a missing server - saying so would send the owner looking for the wrong thing.
            if (found.RuntimeProblem != null) { PrintRuntimeProblem(found); return 1; }

            if (found.Generation == null) { PrintNeedServer(found); return 1; }

            switch (found.Generation)
            {
                case "old":
                    if (!OldGenerationIsSupported()) { PrintTooOld(); return 1; }
                    Console.WriteLine($"{Constants.LogPrefix} RWT 26.5.x server detected.");
                    return Main_.RunAndStartServer(args);
                case "rt":
                    return RunPayload(args, PayloadRt, "RWT server with the renamed RTServer assembly detected");
                default:
                    return RunPayload(args, PayloadNew, "RWT 26.6.x server detected");
            }
        }

        // The file set reads as 26.5.x, but 26.4.18.1 ships TCPNetwork.dll without this type - Harmony finds that late.
        internal const string OldGenerationProbeType = "TCPNetwork.ServerClient";

        private static bool OldGenerationIsSupported()
        {
            try
            {
                // By name, not by scanning: RWT resolves lazily, so nothing has pulled TCPNetwork in at this point.
                var tcp = System.Reflection.Assembly.Load(new System.Reflection.AssemblyName("TCPNetwork"));
                return tcp?.GetType(OldGenerationProbeType, throwOnError: false) != null;
            }
            catch { }
            // Could not tell. Running is the right default: refusing a server that would have worked is the worse error.
            return true;
        }

        private static void PrintTooOld()
        {
            TextWriter w = Console.Error;
            w.WriteLine();
            w.WriteLine($"{Constants.LogPrefix} This RimWorld Together release is older than Colony Nexus supports.");
            w.WriteLine();
            w.WriteLine($"  Its TCPNetwork.dll has no {OldGenerationProbeType}, which Colony Nexus patches on every");
            w.WriteLine("  connection. RWT moved that type after 26.4.18.1, so 26.5.24.1 is the oldest release");
            w.WriteLine($"  Colony Nexus v{KmhVersion.Display} runs on.");
            w.WriteLine();
            w.WriteLine("  Nothing has been patched and no Colony Nexus data has been touched. Update RimWorld Together");
            w.WriteLine("  to 26.5.24.1 or newer and start the addon again.");
            WaitForEnter(w);
        }

        // A double-clicked window must not close before the refusal above it can be read.
        private static void WaitForEnter(TextWriter w)
        {
            w.WriteLine();
            w.WriteLine("Press Enter to exit...");
            try { Console.ReadLine(); } catch { }
        }

        private static void WriteBanner(TextWriter w, string title)
        {
            string line = new string('=', 70);
            w.WriteLine();
            w.WriteLine(line);
            w.WriteLine(title);
            w.WriteLine(line);
            w.WriteLine();
        }

        private static int RunPayload(string[] args, string resource, string what)
        {
            Console.WriteLine($"{Constants.LogPrefix} {what} - using the {Path.GetFileNameWithoutExtension(resource)} payload.");
            try
            {
                using Stream s = typeof(Bootstrap).Assembly.GetManifestResourceStream(resource);
                if (s == null)
                {
                    Console.Error.WriteLine($"{Constants.LogPrefix} No {resource} payload embedded - build the "
                                          + "payload flavors first, then the launcher.");
                    return 1;
                }
                byte[] bytes = new byte[s.Length];
                s.ReadExactly(bytes, 0, bytes.Length);
                var payload = System.Reflection.Assembly.Load(bytes);
                object result = payload.GetType("KMHServerAddon.Main_")
                                       .GetMethod("RunAndStartServer")
                                       .Invoke(null, new object[] { args });
                return (int)result;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"{Constants.LogPrefix} {resource} payload failed to start: {ex}");
                return 1;
            }
        }

        private static Process _server;

        // A stop sent to the launcher alone is passed on, so the server saves instead of being killed with it.
        private static void OnLauncherExit(object sender, EventArgs e) => Maintenance.KmhParentWatch.ForwardStop(_server);

        // The copy that is the real server: its launcher is what was stopped, so stop the same way a close would.
        private static void LauncherGone()
        {
            Console.WriteLine($"{Constants.LogPrefix} The launcher that started this server has exited - stopping the server.");
            Environment.Exit(0);
        }

        // A shortcut or scheduled task starting in System32 would otherwise make a fresh server there, beside the real one.
        private static void StartInProgramFolderIfStray()
        {
            try
            {
                string cwd = Directory.GetCurrentDirectory(), to = StrayStartTarget(cwd, AppContext.BaseDirectory);
                if (to == null) return;
                Directory.SetCurrentDirectory(to);
                Console.WriteLine($"{Constants.LogPrefix} Started in {cwd}, which holds no server data - using the program folder {to}, "
                                + "where KMH-Data is. Set the shortcut's or task's start-in folder to it to silence this.");
            }
            catch (Exception ex) { Console.Error.WriteLine($"{Constants.LogPrefix} Could not check the start folder: {ex.Message}"); }
        }

        // The program folder only when the start folder has neither KMH-Data nor Configs and the program folder has KMH-Data.
        internal static string StrayStartTarget(string cwd, string programDir)
        {
            if (string.IsNullOrEmpty(cwd) || string.IsNullOrEmpty(programDir)) return null;
            string from = Path.GetFullPath(cwd).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string to = Path.GetFullPath(programDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(from, to, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return null;
            if (Directory.Exists(Path.Combine(from, Persistence.KmhDataPaths.FolderName)) || Directory.Exists(Path.Combine(from, "Configs"))) return null;
            return Directory.Exists(Path.Combine(to, Persistence.KmhDataPaths.FolderName)) ? to : null;
        }

        private static int ReExecWithR2RDisabled(string[] args)
        {
            try
            {
                string self = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule.FileName;
                ProcessStartInfo psi = new ProcessStartInfo(self) { UseShellExecute = false };
                foreach (string a in args) psi.ArgumentList.Add(a);
                psi.Environment[ReExecMarker]      = "1";
                psi.Environment["DOTNET_ReadyToRun"] = "0";   // force IL JIT so MonoMod can patch RWT
                psi.Environment["DOTNET_TieredPGO"]  = "0";
                Maintenance.KmhParentWatch.MarkChild(psi);
                using Process proc = Process.Start(psi);
                _server = proc;
                AppDomain.CurrentDomain.ProcessExit += OnLauncherExit;
                try { Maintenance.KmhShutdown.HookStopSignals(() => Maintenance.KmhParentWatch.ForwardStop(_server)); }
                catch (Exception ex) { Console.Error.WriteLine($"{Constants.LogPrefix} Could not hook stop signals: {ex.Message}"); }
                proc.WaitForExit();
                return proc.ExitCode;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"{Constants.LogPrefix} Re-launch failed: {ex.Message}");
                return 1;
            }
        }

        private static void PrintDiscovery(RwtDiscovery.Result found)
        {
            Console.WriteLine($"{Constants.LogPrefix} discovery: folder {found.Directory}");
            foreach (RwtDiscovery.Candidate c in found.Checked)
                Console.WriteLine($"{Constants.LogPrefix} discovery:   {c}");
            foreach (string n in found.Notes)
                Console.WriteLine($"{Constants.LogPrefix} discovery:   {n}");
            Console.WriteLine($"{Constants.LogPrefix} discovery: selected="
                + $"{(found.SelectedExe == null ? "(none)" : Path.GetFileName(found.SelectedExe))} "
                + $"serverDll={found.ServerDll ?? "(none)"} loose={found.LooseLayout} "
                + $"generation={found.Generation ?? "(undetermined)"}");
            if (found.Fingerprint != null)
                Console.WriteLine($"{Constants.LogPrefix} discovery: cache key {found.Fingerprint}");
        }

        private static void PrintRuntimeProblem(RwtDiscovery.Result found)
        {
            var w = Console.Error;
            WriteBanner(w, $"  {Constants.DisplayName} - RimWorld Together found, but its .NET runtime is missing");
            w.WriteLine("The RimWorld Together server IS present - this is not a missing-server problem.");
            w.WriteLine();
            w.WriteLine($"  folder: {found.Directory}");
            w.WriteLine($"  server: {(found.SelectedExe == null ? found.ServerDll : Path.GetFileName(found.SelectedExe))}");
            w.WriteLine();
            w.WriteLine($"  {found.RuntimeProblem}");
            w.WriteLine();
            w.WriteLine("Slim RimWorld Together downloads do not bundle .NET - the runtime has to be");
            w.WriteLine("installed on the host: https://dotnet.microsoft.com/download");
            WaitForEnter(w);
        }

        // Separates "no server here" from "server here but unusable" - the two have different fixes.
        private static void PrintNeedServer(RwtDiscovery.Result found)
        {
            var w = Console.Error;
            WriteBanner(w, found.SelectedExe == null
                ? $"  {Constants.DisplayName} - no RimWorld Together server found"
                : $"  {Constants.DisplayName} - found the server, but could not start it");
            w.WriteLine("Folder searched:");
            w.WriteLine($"  {found.Directory}");
            w.WriteLine();

            w.WriteLine("Executables checked (in order):");
            List<string> names = new List<string>(RwtDiscovery.CandidateNames());
            foreach (string n in names)
            {
                RwtDiscovery.Candidate c = found.Checked.Find(
                    x => string.Equals(Path.GetFileName(x.Path), n, StringComparison.OrdinalIgnoreCase));
                if (c == null) w.WriteLine($"  {n,-22} not present");
                else if (c.Rejection != null) w.WriteLine($"  {n,-22} rejected: {c.Rejection}");
                else w.WriteLine($"  {n,-22} SELECTED");
            }
            w.WriteLine();

            foreach (string note in found.Notes) w.WriteLine($"  {note}");

            if (found.SelectedExe != null)
            {
                w.WriteLine($"Selected: {Path.GetFileName(found.SelectedExe)} (carries {found.ServerDll})");
                if (found.LoadFailure != null)
                {
                    w.WriteLine($"But its managed assembly could not be used:");
                    w.WriteLine($"  {found.LoadFailure}");
                }
                else
                {
                    w.WriteLine("Its assemblies loaded, but the set doesn't match any RWT generation Colony Nexus knows:");
                    w.WriteLine($"  expected {RwtDiscovery.ServerDllOld} or {RwtDiscovery.ServerDllRt}, plus either");
                    w.WriteLine("  RTShared.dll + RTNetwork.dll (26.6.x) or Shared.dll + TCPNetwork.dll (26.5.x).");
                    w.WriteLine($"  Present in {Path.GetFileName(found.CacheDir)}: {DescribeCache(found.CacheDir)}");
                    w.WriteLine();
                    w.WriteLine("  This usually means a newer RWT release than this Colony Nexus build supports.");
                }
                w.WriteLine();
                w.WriteLine("If the extraction itself looks damaged (a half-full disk will do it): stop the");
                w.WriteLine("addon, delete the .rwt-runtime folder, and run it again - that forces a clean");
                w.WriteLine("re-extraction. Keep this output if you need to report the problem.");
            }
            else
            {
                w.WriteLine("Colony Nexus runs on top of RimWorld Together - it does not include it");
                w.WriteLine("(RWT's license forbids redistributing it). Put the official RimWorld");
                w.WriteLine("Together server executable in the folder above, next to KMHServerAddon.exe,");
                w.WriteLine("then run KMHServerAddon.exe (NOT the RWT server). Needs the .NET 10 runtime unless this is");
                w.WriteLine("a -selfcontained zip. 'KMHServerAddon setup' installs the RWT server for you, checksum-verified.");
                w.WriteLine();
                w.WriteLine("Hosting panel locked to ./GameServer? Rename the addon to GameServer and the real");
                w.WriteLine("RWT server to GameServer.rwt - Colony Nexus identifies the server by its contents, so");
                w.WriteLine("it will not pick itself.");
            }

            WaitForEnter(w);
        }

        private static string DescribeCache(string cache)
        {
            try
            {
                List<string> interesting = new List<string>();
                foreach (string f in Directory.GetFiles(cache, "*.dll"))
                {
                    string n = Path.GetFileName(f);
                    if (n.StartsWith("System.", StringComparison.OrdinalIgnoreCase)) continue;
                    interesting.Add(n);
                }
                return interesting.Count == 0 ? "(nothing)" : string.Join(", ", interesting);
            }
            catch { return "(cache folder missing)"; }
        }
    }
}
