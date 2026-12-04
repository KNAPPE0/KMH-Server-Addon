using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Maintenance
{
    // Everything written passes through KmhRedact, because this archive is meant to be handed to a stranger.
    internal static class KmhSupportBundle
    {
        private const int MaxLogBytes = 512 * 1024;
        private const int MaxLogFiles = 3;
        private const int KeepBundles = 5;

        internal static string OutputDir => Path.Combine(KmhDataPaths.Folder, "Support");

        internal static bool Create(Action<string> reply)
        {
            try
            {
                PrimeKnownSecrets();

                string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                Directory.CreateDirectory(OutputDir);
                string zipPath = Path.Combine(OutputDir, $"kmh-support-{stamp}.zip");

                using (FileStream fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write))
                using (ZipArchive zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    Write(zip, "README.txt", Readme());
                    Write(zip, "identity.txt", Identity());
                    Write(zip, "features.txt", FeatureState());
                    Write(zip, "economy.txt", EconomySummary());
                    AddConfigs(zip);
                    AddIfExists(zip, "status.json", KmhDataPaths.StatusFile);
                    Write(zip, "health.txt", Health());
                    AddIfExists(zip, "migration-latest.txt", KmhDataPaths.MigrationReportLatest);
                    AddLogs(zip);
                    AddKmhDiagnostics(zip);
                }

                PruneOldBundles(zipPath);

                long kb = new FileInfo(zipPath).Length / 1024;
                reply($"Support bundle written: {zipPath} ({kb} KB)");
                reply("Secrets are redacted. Review it before sharing if you like - it is plain text inside.");
                ServerLog.Info($"Support bundle created ({kb} KB).");
                return true;
            }
            catch (Exception ex)
            {
                reply($"Could not create the support bundle: {ex.Message}");
                ServerLog.Warn($"Support bundle failed: {ex.Message}");
                return false;
            }
        }

        internal static string Health()
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== Colony Nexus health ===");
            sb.AppendLine($"Readiness   : {KmhReadiness.Describe()}");
            sb.AppendLine($"Persistence : {Persistence.JsonFileStore.DescribeHealth()}");
            sb.AppendLine($"Maintenance : {KmhMaintenanceGate.Describe()}");
            sb.AppendLine($"Reset       : {(Features.Economy.KmhEconomyReset.InProgress ? "in progress (" + Features.Economy.KmhEconomyReset.ActivePhase + ")" : "idle")}");
            sb.AppendLine($"DataGen     : {Features.Economy.KmhEconomyReset.Generation}");
            sb.AppendLine($"Recovery    : {Features.Recovery.RecoveryStore.HeldCount} record(s) held");
            sb.AppendLine($"Diagnostics : {(Diagnostics.KmhLogSink.Started ? Path.GetFileName(Diagnostics.KmhLogSink.CurrentFile) : "sink not started")}"
                        + $", queued {Diagnostics.KmhLogSink.QueueDepth}, dropped {Diagnostics.KmhLogSink.DroppedCount}");
            sb.AppendLine($"GeneratedUtc: {DateTime.UtcNow:O}");
            return sb.ToString();
        }

        // Nothing else prunes these, and an owner reporting a series of problems would accumulate one per attempt.
        private static void PruneOldBundles(string keep)
        {
            try
            {
                var files = new List<FileInfo>(new DirectoryInfo(OutputDir).GetFiles("kmh-support-*.zip"));
                files.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                for (int i = KeepBundles; i < files.Count; i++)
                    if (!string.Equals(files[i].FullName, keep, StringComparison.OrdinalIgnoreCase)) files[i].Delete();
            }
            catch (Exception ex) { ServerLog.Warn($"Support bundle: could not prune old bundles - {ex.Message}"); }
        }

        // Load the secrets this build knows so they can be scrubbed from log text too, not just from config keys.
        private static void PrimeKnownSecrets()
        {
            try { KmhRedact.RegisterSecret(Features.Discord.DiscordConfig.LoadOrDefault()?.BotToken); } catch { }
        }

        private static string Readme() =>
            "Colony Nexus support bundle\r\n\r\n"
          + "Diagnostic snapshot for reporting a Colony Nexus problem. Configs and logs here have been passed through the Colony Nexus\r\n"
          + "redaction: bot tokens, API tokens, webhooks, passwords and similar values are replaced with "
          + KmhRedact.Mask + ".\r\n\r\n"
          + "Not included: executables, backups, media cache, Workshop content, save data, full chat history.\r\n";

        private static string Identity()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Colony Nexus build  : {KmhVersion.Display}");
            sb.AppendLine($"Protocol version    : {SubProtocol.KmhProtocol.CurrentVersion}");
            sb.AppendLine($"Config schema       : {KmhVersion.ConfigSchema}");
            sb.AppendLine($"Data schema         : {KmhVersion.DataSchema}");
            sb.AppendLine($"Capabilities        : {SubProtocol.KmhCapabilities.Manifest}");
            sb.AppendLine($"Server name         : {KmhServerIdentity.Name}");
            sb.AppendLine($"OS                  : {Environment.OSVersion}");
            sb.AppendLine($"64-bit process      : {Environment.Is64BitProcess}");
            sb.AppendLine($"Runtime             : {Environment.Version}");
            sb.AppendLine($"Processors          : {Environment.ProcessorCount}");
            try { sb.AppendLine($"Discord token source: {Features.Discord.DiscordTokenSource.Describe()}"); } catch { }
            return KmhRedact.Text(sb.ToString());
        }

        private static string FeatureState()
        {
            var sb = new StringBuilder();
            try
            {
                sb.AppendLine("Features.json gates:");
                foreach (string d in Features.FeaturesConfig.Current.DisabledList()) sb.AppendLine($"  DISABLED {d}");
                sb.AppendLine("Subsystems:");
                sb.AppendLine($"  Frontier            : {Features.Frontier.FrontierConfig.Current.Enabled}");
                sb.AppendLine($"  Media resolver      : {Features.Media.MediaConfig.Current.Images.ResolverEnabled}");
                sb.AppendLine($"  Chat image previews : {Features.Chat.ChatConfig.Current.AllowImagePreviews}");
                sb.AppendLine($"  Staff badges        : {Features.Identity.StaffConfig.Current.ShowStaffBadges}");
                sb.AppendLine($"  Site archetypes     : {Features.Sites.SitesConfig.Current.Archetypes.Enabled}");
            }
            catch (Exception ex) { sb.AppendLine("  (unavailable: " + ex.Message + ")"); }
            return sb.ToString();
        }

        // The RESOLVED policy, because the granular fee/cooldown fields only apply under EconomyMode=Custom.
        private static string EconomySummary()
        {
            var sb = new StringBuilder();
            try
            {
                Features.Economy.EconomyPolicy p = Features.Economy.EconomyConfig.Current.ResolvePolicy();
                sb.AppendLine($"EconomyMode        : {p.Mode}");
                sb.AppendLine($"Deposit fee        : {p.DepositFeePct}%   cooldown {p.DepositCooldownSec}s");
                sb.AppendLine($"Withdraw fee       : {p.WithdrawFeePct}%   cooldown {p.WithdrawCooldownSec}s");
                sb.AppendLine($"Personal access    : {p.PersonalAccess}");
                sb.AppendLine($"Guild access       : {p.GuildAccess}");
                sb.AppendLine($"Blocked in raid    : {p.BlockDuringRaid}");
                sb.AppendLine($"Max silver / tx    : {Features.Economy.EconomyConfig.Current.Treasury.MaxSilverDepositPerTx}");
                sb.AppendLine($"Max items / tx     : {Features.Economy.EconomyConfig.Current.Treasury.MaxItemDepositQtyPerTx}");
            }
            catch (Exception ex) { sb.AppendLine("(unavailable: " + ex.Message + ")"); }
            return sb.ToString();
        }

        private static void AddConfigs(ZipArchive zip)
        {
            string dir = Path.Combine(KmhDataPaths.Folder, "Config");
            if (!Directory.Exists(dir)) return;
            foreach (string f in Directory.GetFiles(dir, "*.json", SearchOption.AllDirectories))
            {
                try
                {
                    string rel = "config/" + f.Substring(dir.Length).TrimStart(Path.DirectorySeparatorChar, '/').Replace('\\', '/');
                    Write(zip, rel, KmhRedact.Json(File.ReadAllText(f)));
                }
                catch (Exception ex) { ServerLog.Warn($"Support bundle: skipped {Path.GetFileName(f)} - {ex.Message}"); }
            }
        }

        private static void AddLogs(ZipArchive zip)
        {
            try
            {
                string dir = Path.Combine(Master.MainPath ?? Directory.GetCurrentDirectory(), "Logs", "System");
                if (!Directory.Exists(dir)) return;
                AddNewestTails(zip, dir, "*.txt", "logs/");
            }
            catch (Exception ex) { ServerLog.Warn($"Support bundle: logs skipped - {ex.Message}"); }
        }

        private static void AddKmhDiagnostics(ZipArchive zip)
        {
            try
            {
                Diagnostics.KmhLogSink.FlushForTest();   // whatever is queued belongs in the bundle too
                string dir = KmhDataPaths.DebugDir;
                if (!Directory.Exists(dir)) return;
                AddNewestTails(zip, dir, "KMH-*.log", "kmh-diagnostics/");
            }
            catch (Exception ex) { ServerLog.Warn($"Support bundle: Colony Nexus diagnostics skipped - {ex.Message}"); }
        }

        private static void AddNewestTails(ZipArchive zip, string dir, string pattern, string folder)
        {
            var files = new List<FileInfo>(new DirectoryInfo(dir).GetFiles(pattern));
            files.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));

            // Addresses too: RWT's handshake lines and KMH's refusals quote player IPs, and this bundle goes to a stranger.
            for (int i = 0; i < files.Count && i < MaxLogFiles; i++)
                Write(zip, folder + files[i].Name, KmhRedact.Outward(KmhRedact.Text(Tail(files[i].FullName, MaxLogBytes))));
        }

        private static string Tail(string path, int maxBytes)
        {
            using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length > maxBytes) fs.Seek(-maxBytes, SeekOrigin.End);
            using StreamReader sr = new StreamReader(fs);
            return sr.ReadToEnd();
        }

        private static void AddIfExists(ZipArchive zip, string entry, string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                string body = File.ReadAllText(path);
                Write(zip, entry, entry.EndsWith(".json", StringComparison.Ordinal) ? KmhRedact.Json(WithoutHostPaths(body)) : KmhRedact.Text(body));
            }
            catch (Exception ex) { ServerLog.Warn($"Support bundle: skipped {entry} - {ex.Message}"); }
        }

        // status.json names the data folder by its absolute path, which carries the host's account name; the folder
        // name is all a helper needs (the operator console strips it the same way).
        internal static string WithoutHostPaths(string json)
        {
            try
            {
                Newtonsoft.Json.Linq.JObject o = Newtonsoft.Json.Linq.JObject.Parse(json);
                if (o["DataFolder"] is Newtonsoft.Json.Linq.JValue { Type: Newtonsoft.Json.Linq.JTokenType.String } v)
                    o["DataFolder"] = Path.GetFileName(((string)v).TrimEnd('/', '\\'));
                return o.ToString();
            }
            catch (Newtonsoft.Json.JsonException) { return json; }
        }

        private static void Write(ZipArchive zip, string entry, string content)
        {
            ZipArchiveEntry e = zip.CreateEntry(entry, CompressionLevel.Optimal);
            using Stream s = e.Open();
            using StreamWriter w = new StreamWriter(s, new UTF8Encoding(false));
            w.Write(content ?? "");
        }
    }
}
