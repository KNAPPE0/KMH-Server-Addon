using System;
using System.Collections.Generic;
using System.IO;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Maintenance
{
    // Runs before the new migration and before any economy system initializes, or a mixed config set reaches them.
    internal static class KmhMigrationRecovery
    {
        // Set when configs were put back this boot, so boot re-reads every one it had already loaded.
        internal static bool RolledBackThisBoot { get; private set; }

        // Reload areas boot applies after this point anyway (CommsStartup.ApplyAtBoot; the Discord bridge starts later).
        internal static readonly HashSet<string> AppliedElsewhereAtBoot =
            new HashSet<string>(StringComparer.Ordinal) { "chat", "media", "staff", "features", "discord" };

        public static void RecoverIfIncomplete()
        {
            KmhMigrationJournal journal = KmhMigrationJournal.Read();
            if (!KmhMigrationJournal.NeedsRecovery(journal)) { KmhMigrationJournal.Clear(); return; }

            string backupRoot = string.IsNullOrEmpty(journal.BackupDirName)
                ? null : Path.Combine(KmhDataPaths.BackupRoot, journal.BackupDirName);

            if (backupRoot == null || !Directory.Exists(backupRoot))
            {
                ServerLog.Error($"Migration recovery: previous migration ({journal.Id}) did not commit, but its backup " +
                                $"'{journal.BackupDirName}' is missing. Configs left as-is; review KMH-Data-Backups.");
                KmhMigrationJournal.Clear();
                return;
            }

            // The stamp goes back first, with the configs it describes: a migration that stamped and then lost its commit
            // would otherwise leave old files under a new stamp, and the next start would never migrate them again.
            int before = SchemaOf(backupRoot);
            int stamped = KmhDataMeta.AppliedConfigSchema;
            // Only a raised stamp needs a rewind, and the stamp is raised after the last step: these configs are complete.
            if (before >= 0 && !KmhDataMeta.RewindConfigSchema(before, out string rewindErr))
            {
                ServerLog.Error($"Migration recovery: could not put the config schema back to v{before} ({rewindErr}). The interrupted " +
                                $"migration ({journal.Id}) had already finished and stamped v{stamped}, so its configs are kept as they are.");
                KmhMigrationJournal.Clear();
                return;
            }

            int restored = RestoreConfigsFrom(backupRoot);
            RolledBackThisBoot |= restored > 0;
            ServerLog.Warn($"Migration recovery: previous migration ({journal.Id}) was interrupted - rolled {restored} config(s) " +
                           $"back to the pre-migration backup '{journal.BackupDirName}'"
                           + (before >= 0 ? $" (config schema v{before}); the migration runs again now." : "."));
            KmhMigrationJournal.Clear();
        }

        // The schema the backup was taken under; -1 when its stamp is missing or unreadable.
        private static int SchemaOf(string backupRoot)
        {
            string meta = Path.Combine(backupRoot, KmhConfigRecovery.GetRelative(KmhDataPaths.Folder, KmhDataPaths.MetaFile));
            try
            {
                return File.Exists(meta) && Newtonsoft.Json.JsonConvert.DeserializeObject<KmhDataMeta>(File.ReadAllText(meta)) is KmhDataMeta m
                    ? m.ConfigSchema : -1;
            }
            catch (Exception) { return -1; }
        }

        // Only a backup that load-tests clean is restored, so recovery never swaps one bad file for another.
        private static int RestoreConfigsFrom(string backupRoot)
        {
            int n = 0;
            foreach ((string name, string activePath, object sample) in KmhConfigValidation.ConfigTargets())
            {
                string rel = KmhConfigRecovery.GetRelative(KmhDataPaths.Folder, activePath);
                string backupCopy = Path.Combine(backupRoot, rel);
                if (!File.Exists(backupCopy)) continue;
                if (KmhConfigRecovery.RestoreFile(activePath, backupCopy, sample, out string err)) n++;
                else ServerLog.Warn($"Migration recovery: could not restore {name} ({err}).");
            }
            return n;
        }
    }
}
