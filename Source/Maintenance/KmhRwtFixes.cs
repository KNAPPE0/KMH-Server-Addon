#if RWT_RT
using System;
using System.IO;
using System.Reflection;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.Maintenance
{
    // The repairs for RWT itself are bound to its newer types, so they sit in their own assembly inside this one.
    internal static class KmhRwtFixes
    {
        internal const string Resource = "KMHAddon.RwtFixes.dll";
        internal static readonly Version First = new Version(26, 11, 21, 1), Newest = new Version(26, 12, 31, 1);

        internal static bool Fits(string rwt) => Version.TryParse(rwt, out Version v) && v >= First && v <= Newest;

        internal static void Install()
        {
            string rwt = RwtCompat.ExecutableVersion;
            if (!Fits(rwt))
            {
                ServerLog.Verbose($"RWT fixes: written for RWT {First} to {Newest}; this is {rwt}, so RWT runs as it is.");
                return;
            }
            try { Load().GetType("KMHServerAddon.RwtFixes.Fixes").GetMethod("Install").Invoke(null, new object[] { (Action<string>)(s => ServerLog.Info("RWT fixes: " + s)) }); }
            catch (Exception ex) { ServerLog.Error("RWT fixes: could not be started, so RWT runs as it is", ex); }
        }

        internal static Assembly Load()
        {
            using (Stream s = typeof(KmhRwtFixes).Assembly.GetManifestResourceStream(Resource) ?? throw new FileNotFoundException(Resource))
            using (var m = new MemoryStream()) { s.CopyTo(m); return Assembly.Load(m.ToArray()); }
        }
    }
}
#endif
