using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Features.Transfers;

namespace KMHServerAddon.Persistence
{
    // Queued as a marker file so an external RWT rollback tool can drop one, and applied at boot before stores load.
    internal static class KmhDataRestore
    {
        // The marker's optional second line: the owner accepts losing what the transfer journal holds in flight.
        internal const string DropUnsettled = "drop-unsettled";
        // Written by 'kmh restore' on a running server: only these were accepted, not what starts before the restart.
        internal const string Accepted = "accepted:";

        // First line the backup, then any words; a tool's one-line marker reads as before.
        internal static string[] ReadMarker(string marker)
            => File.ReadAllText(marker).Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();

        public static void ApplyPendingRestore()
        {
            string marker = KmhDataPaths.RestoreRequestFile;
            string spec;
            bool drop;
            HashSet<string> accepted;
            try
            {
                if (!File.Exists(marker)) return;
                string[] lines = ReadMarker(marker);
                spec = lines.FirstOrDefault() ?? "";
                drop = lines.Skip(1).Contains(DropUnsettled, StringComparer.OrdinalIgnoreCase);
                accepted = AcceptedIn(lines);
            }
            catch (Exception ex) { ServerLog.Warn($"Restore marker unreadable: {ex.Message}"); return; }

            // Consume the marker regardless of outcome, so a bad spec can't loop the restore every boot.
            TryDeleteMarker(marker);

            if (string.IsNullOrWhiteSpace(spec)) { ServerLog.Warn("Restore marker was empty - ignoring."); return; }

            string src = KmhDataBackup.ResolvePath(spec);
            HashSet<string> atRisk = src == null ? new HashSet<string>() : AtRisk(src, KmhRwtTransfers.UnsettledIdsIn(KmhDataPaths.RwtTransfersFile));
            string why = Refusal(atRisk, drop, accepted);
            if (why != null)
            {
                ServerLog.Error($"Restore NOT applied for '{spec}': {why}.");
                // Colonies an RWT rollback already rewound must not be played against KMH-Data that was not.
                Maintenance.KmhReadiness.Failed($"the restore of '{spec}' was not applied: {why}. Restart to run on the current "
                    + $"data, or queue it again with '{DropUnsettled}' to accept what is in flight then");
                return;
            }

            ServerLog.Warn($"Restore requested: '{spec}'" + (drop ? $" ({DropUnsettled})" : "") + ". Applying to KMH-Data before load...");
            if (KmhDataBackup.Restore(spec, out string safety, out string err))
                ServerLog.Success($"Restore complete from '{spec}'." + (safety != null ? $" Previous data saved as '{safety}'." : ""));
            else
                ServerLog.Error($"Restore FAILED for '{spec}': {err}. Continuing with existing KMH-Data.");
        }

        // Resolved now and stored as a concrete backup name, so "latest" cannot drift if a backup lands before restart.
        public static bool Queue(string spec, bool dropUnsettled, out string resolved, out string error, out int atRisk)
        {
            resolved = null; error = null; atRisk = 0;
            string path = KmhDataBackup.ResolvePath(spec);
            if (path == null) { error = $"no backup matches '{spec}'"; return false; }
            resolved = Path.GetFileName(path);
            HashSet<string> ids = AtRisk(path, new HashSet<string>(KmhRwtTransfers.Unsettled().Select(r => r.Id), StringComparer.Ordinal));
            atRisk = ids?.Count ?? -1;
            if (atRisk != 0 && !dropUnsettled)
            {
                error = AtRiskText(atRisk) + $". Let them settle ('kmh inspect transfers') and queue it again, or run "
                      + $"'kmh restore {resolved} {DropUnsettled}' to accept that";
                return false;
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(KmhDataPaths.RestoreRequestFile));
                File.WriteAllText(KmhDataPaths.RestoreRequestFile, resolved + (dropUnsettled
                    ? "\n" + DropUnsettled + "\n" + Accepted + (ids == null ? "*" : string.Join(",", ids.OrderBy(x => x, StringComparer.Ordinal)))
                    : ""));
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        // Why a queued restore must not run now, or null; atRisk null means a journal could not be read.
        internal static string Refusal(HashSet<string> atRisk, bool drop, HashSet<string> accepted)
        {
            bool all = drop && (accepted == null || accepted.Contains("*"));
            if (atRisk == null) return all ? null : AtRiskText(-1);
            if (!drop) return atRisk.Count > 0 ? AtRiskText(atRisk.Count) : null;
            if (all) return null;
            int since = atRisk.Count(id => !accepted.Contains(id));
            return since > 0 ? $"{since} gift(s), trade(s) or market payment(s) began after it was queued, and queuing it accepted losing only those in flight then" : null;
        }

        // Null without an accepted line: a tool's drop-unsettled marker, written with the server stopped, accepts all.
        internal static HashSet<string> AcceptedIn(string[] lines)
        {
            string line = lines.Skip(1).FirstOrDefault(l => l.StartsWith(Accepted, StringComparison.OrdinalIgnoreCase));
            return line == null ? null
                : new HashSet<string>(line.Substring(Accepted.Length).Split(',').Select(s => s.Trim()).Where(s => s.Length > 0), StringComparer.Ordinal);
        }

        // The journal goes back to the backup's while colonies stay as they are: what is in flight now is lost,
        // and what the backup still owes but has since settled can arrive twice. Null when either journal is unreadable.
        internal static HashSet<string> AtRisk(string backupDir, HashSet<string> liveOpen)
        {
            string rel = Path.GetRelativePath(KmhDataPaths.Folder, KmhDataPaths.RwtTransfersFile);
            HashSet<string> then = KmhRwtTransfers.UnsettledIdsIn(Path.Combine(backupDir, rel));
            if (liveOpen == null || then == null) return null;
            var all = new HashSet<string>(liveOpen, StringComparer.Ordinal);
            all.UnionWith(then);
            return all;
        }

        internal static int TransfersAtRisk(string backupDir, HashSet<string> liveOpen) => AtRisk(backupDir, liveOpen)?.Count ?? -1;

        internal static string AtRiskText(int risk) => risk < 0
            ? "the transfer journal, live or in the backup, could not be read, so gifts, trades or market payments in flight could be lost or delivered twice"
            : $"{risk} gift(s), trade(s) or market payment(s) are in flight now or owed in the backup; a restore puts the transfer "
              + "journal back while colonies stay as they are, so those sent since the backup are lost and those settled since can arrive twice";

        private static void TryDeleteMarker(string marker)
        {
            try { if (File.Exists(marker)) File.Delete(marker); }
            catch (Exception ex) { ServerLog.Warn($"Could not clear restore marker: {ex.Message}"); }
        }
    }
}
