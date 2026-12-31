using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using KMH.Sdk.Server;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Extensibility
{
    // Every load step is caught separately, so a broken extension is skipped rather than taking KMH down with it.
    internal static class ExtensionLoader
    {
        private static readonly List<LoadedExtension> _loaded = new List<LoadedExtension>();

        public static IReadOnlyList<LoadedExtension> Loaded => _loaded;

        public static void DiscoverAndLoad()
        {
            string dir = Path.Combine(KmhDataPaths.AddonDir, "kmh-extensions");
            bool created = !Directory.Exists(dir);
            // Refreshed on every boot, so an upgraded server never keeps an older guide.
            try
            {
                Directory.CreateDirectory(dir);
                string readme = Path.Combine(dir, "README.txt");
                if (!File.Exists(readme) || File.ReadAllText(readme) != ExtensionsReadme.Content) File.WriteAllText(readme, ExtensionsReadme.Content);
            }
            catch { /* lazy folder; not a fatal startup blocker */ }
            if (created)
            {
                ServerLog.Diag("Extensions: kmh-extensions/ folder created (empty).");
                return;
            }

            string[] dlls;
            try { dlls = Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories); }
            catch (Exception ex)
            {
                ServerLog.Warn($"Extensions: scan failed at {dir}: {ex.Message}");
                return;
            }
            if (dlls.Length == 0)
            {
                ServerLog.Diag("Extensions: kmh-extensions/ present but empty.");
                return;
            }

            foreach (string dllPath in LoadOrder(dir, dlls))
            {
                try { TryLoadAssembly(dllPath); }
                catch (Exception ex) { ServerLog.Warn($"Extensions: skipped '{Path.GetFileName(dllPath)}': {ex.Message}"); }
            }
            ServerLog.Info($"Extensions: {_loaded.Count} loaded.");
        }

        public static void ShutdownAll()
        {
            foreach (LoadedExtension ext in _loaded)
            {
                // Bounded like every other shutdown step: a hung extension must not hold the exit.
                try
                {
                    if (!System.Threading.Tasks.Task.Run(() => ext.Instance.Shutdown()).Wait(TimeSpan.FromSeconds(5)))
                        ServerLog.Warn($"Extension '{ext.Name}' Shutdown did not finish within 5 s - continuing.");
                }
                catch (Exception ex)
                {
                    ServerLog.Warn($"Extension '{ext.Name}' Shutdown threw: {(ex as AggregateException)?.InnerException?.Message ?? ex.Message}");
                }
            }
        }

        // Hook precedence ("first denial wins") follows this. Shallower first, then by name ignoring case: the order Windows
        // listed them in under v1.3.1.1, now the same on every host.
        internal static string[] LoadOrder(string dir, string[] dlls)
        {
            string root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            int Depth(string p) => Path.GetRelativePath(root, Path.GetFullPath(p)).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length;
            var ordered = (string[])dlls.Clone();
            Array.Sort(ordered, (a, b) => { int d = Depth(a).CompareTo(Depth(b)); return d != 0 ? d : StringComparer.OrdinalIgnoreCase.Compare(a, b); });
            return ordered;
        }

        // Handed out on their own before this release; run beside the built-in ones they would do everything twice.
        internal static readonly string[] BuiltIn = { "RwtServerFixes", "RwtSlowDownloads" };

        private static void TryLoadAssembly(string dllPath)
        {
            if (Array.IndexOf(BuiltIn, Path.GetFileNameWithoutExtension(dllPath)) >= 0)
            {
                ServerLog.Info($"Extensions: '{Path.GetFileName(dllPath)}' is part of Colony Nexus now and was left out; you can delete that file.");
                return;
            }
            Assembly asm;
            try { asm = Assembly.LoadFrom(dllPath); }
            catch (Exception ex)
            {
                ServerLog.Warn($"Extensions: could not load '{Path.GetFileName(dllPath)}': {ex.Message}");
                return;
            }

            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                // The loader exceptions name the missing dependency, which the outer message alone never does.
                ServerLog.Warn($"Extensions: type load failure in '{Path.GetFileName(dllPath)}':");
                foreach (Exception inner in ex.LoaderExceptions.Take(3))
                {
                    ServerLog.Warn($"  - {inner.Message}");
                }
                types = ex.Types.Where(t => t != null).ToArray();
            }

            foreach (Type t in types)
            {
                if (t.IsAbstract || t.IsInterface) continue;
                if (!typeof(IKmhServerExtension).IsAssignableFrom(t)) continue;
                TryInstantiate(t, dllPath);
            }
        }

        internal static void TryInstantiate(Type type, string sourceDllPath)
        {
            IKmhServerExtension instance;
            string name, version;
            int contract;
            try
            {
                instance = (IKmhServerExtension)Activator.CreateInstance(type);
                name     = string.IsNullOrWhiteSpace(instance.Name)    ? type.FullName : instance.Name;
                version  = string.IsNullOrWhiteSpace(instance.Version) ? "0.0.0"       : instance.Version;
                contract = instance is KMH.Sdk.Server.IKmhSdkTargeted targeted ? targeted.TargetSdkContract : KmhExtensionCompat.Baseline;
            }
            catch (Exception ex)
            {
                ServerLog.Warn($"Extensions: could not instantiate '{type.FullName}' from '{Path.GetFileName(sourceDllPath)}': {ex.Message}");
                return;
            }

            // Refused up front: an incompatible extension otherwise half-loads and fails later as a reflection error.
            if (!KmhExtensionCompat.IsCompatible(contract))
            {
                ServerLog.Warn($"Extensions: skipping '{name}' v{version} - {KmhExtensionCompat.Explain(contract)} " +
                               $"(this server provides SDK contract {KmhExtensionCompat.Current}).");
                return;
            }

            KmhServerHost host = new KmhServerHost(name);
            try { instance.Register(host); }
            catch (Exception ex)
            {
                host.AbandonRegistrations();
                ServerLog.Error($"Extensions: '{name}' v{version} Register() threw - disabling", ex);
                return;
            }
            host.CommitRegistrations();

            _loaded.Add(new LoadedExtension
            {
                Name        = name,
                Version     = version,
                SdkContract = contract,
                SourceDll   = Path.GetFileName(sourceDllPath),
                Instance    = instance,
            });
            ServerLog.Info($"Extensions: loaded '{name}' v{version} (SDK contract {contract}, from {Path.GetFileName(sourceDllPath)})");
        }
    }

    internal sealed class LoadedExtension
    {
        public string                Name        { get; set; }
        public string                Version     { get; set; }
        public int                   SdkContract { get; set; }
        public string                SourceDll   { get; set; }
        public IKmhServerExtension   Instance    { get; set; }
    }
}
