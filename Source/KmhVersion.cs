namespace KMHServerAddon
{
    // Four independent identities: collapsing them would make a cosmetic patch demand a server update.
    internal static class KmhVersion
    {
        public const string Build        = "1.4.1";
        // What operators read; a patch release raises it while clients keep matching on Build.
        public const string Display      = "1.4.1";
        // Names the exact working build behind a public version, so a stale binary is identifiable from a log line.
        public const string BuildTag     = "rel-318";
        // The client release this server ships beside; an older client is asked to update. Pinned by contract §102.
        public const string Client       = "1.4.1";
        // A client of that release older than this build is refused. Paired with the client release: equals the rel number of BuildTag (release-all.ps1).
        public const int    ClientBuild  = 318;
        // What Global lists and a client is told: release and build tag, since rel-307 to rel-310 are all 1.4.0.1, rel-317 is 1.4.0.2 and rel-318 starts 1.4.1.
        public const string Reported     = Display + "+" + BuildTag;
        public const int    ConfigSchema = 8;
        public static int   DataSchema   => Persistence.KmhDataMeta.CurrentFormat;
        public const int    Protocol     = SubProtocol.KmhProtocol.CurrentVersion;

        // The assembly actually running: its module id changes with every compile, so a stale copy cannot pass for this one.
        public static string Assembly
        {
            get
            {
                System.Reflection.Assembly a = typeof(KmhVersion).Assembly;
                return $"{a.GetName().Name} {a.GetName().Version} mvid {a.ManifestModule.ModuleVersionId:N}";
            }
        }

        public static string Summary
            => $"build {Display} ({BuildTag}), config schema {ConfigSchema}, data schema {DataSchema}, protocol {Protocol}";
    }
}
