using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Setup
{
    // A restore or rollback moves what is there aside first, and every backup lists each file's checksum. Old setup
    // backups and moved-aside folders are removed only by the retention rule in Prune.
    internal static class SetupBackup
    {
        // A dot-folder: the server reads every other folder in KMH-Data-Backups as one of its own backups.
        public static string BackupDir(string dir) => Path.Combine(dir, "KMH-Data-Backups", ".setup");

        internal const string MarkerName = ".colony-nexus-setup-rollback.json";
        private static readonly string[] ConfigRoots = { "Configs", "KMH-Data/Config" };

        // Backups this run wrote or restored from and folders it moved data into: never pruned by this run.
        internal static readonly List<string> UsedThisRun = new List<string>();

        // The world, players and both settings sets, or (configsOnly) just the two settings folders.
        public static string Backup(string dir, SetupIo io, string label, Dictionary<string, string> opts, bool configsOnly = false)
        {
            SetupServer.RefuseIfRunning(dir, opts, "back it up");
            string root = BackupDir(dir);
            Directory.CreateDirectory(root);
            string stamp = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}";
            string zipPath = Path.Combine(root, $"colony-nexus-{label}-{stamp}.zip");
            for (int n = 2; File.Exists(zipPath) || File.Exists(zipPath + ".part"); n++)
                zipPath = Path.Combine(root, $"colony-nexus-{label}-{stamp}-{n}.zip");
            string tmp = zipPath + ".part";
            (int files, long bytes) written;
            try { written = WriteZip(dir, tmp, label, configsOnly ? ConfigRoots : SetupServer.DataFolders, configsOnly); }
            catch { SetupRwt.TryDelete(tmp); throw; }
            File.Move(tmp, zipPath);
            UsedThisRun.Add(zipPath);
            // It holds the server's signing key, the bot token and the server password.
            if (!SetupServer.Windows) File.SetUnixFileMode(zipPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            io.Ok($"backup written: {Path.GetRelativePath(dir, zipPath)} ({written.files} files, {written.bytes / 1024 / 1024.0:0.0} MB)");
            return zipPath;
        }

        private static (int files, long bytes) WriteZip(string dir, string tmp, string label, string[] roots, bool configsOnly)
        {
            var manifest = new JArray();
            int files = 0; long bytes = 0;
            var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite };
            // Owner-only from its first byte: a half-written backup already holds the secrets.
            if (!SetupServer.Windows) create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var fs = new FileStream(tmp, create);
            SetupFault.At("backup-part");
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
            foreach (string folder in roots)
            {
                string src = Path.Combine(dir, folder.Replace('/', Path.DirectorySeparatorChar));
                if (!Directory.Exists(src)) continue;
                bool data = string.Equals(folder, Persistence.KmhDataPaths.FolderName, StringComparison.OrdinalIgnoreCase);
                foreach (string f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(dir, f).Replace('\\', '/');
                    if (rel.EndsWith(".setup-tmp", StringComparison.Ordinal)) continue;
                    // The server's own rule: no media cache, debug logs or snapshot archive; a restore carries them across.
                    if (data && !Persistence.KmhDataBackup.WouldBackUp(src, f)) continue;
                    try
                    {
                        using var input = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var sha = SHA256.Create();
                        ZipArchiveEntry e = zip.CreateEntry(rel, CompressionLevel.Fastest);
                        using (Stream o = e.Open())
                        using (var cs = new CryptoStream(o, sha, CryptoStreamMode.Write, leaveOpen: true)) { input.CopyTo(cs); }
                        manifest.Add(new JObject { ["file"] = rel, ["sha256"] = Convert.ToHexString(sha.Hash).ToLowerInvariant(), ["bytes"] = input.Length });
                        files++; bytes += input.Length;
                    }
                    catch (IOException ex) { throw new SetupAbort($"Could not read {rel} for the backup ({ex.Message}). Nothing was changed."); }
                }
            }
            ZipArchiveEntry m = zip.CreateEntry("colony-nexus-backup.json");
            using (var w = new StreamWriter(m.Open()))
                w.Write(new JObject { ["created_utc"] = DateTime.UtcNow.ToString("o"), ["label"] = label, ["scope"] = configsOnly ? "configs" : "data",
                                      ["colony_nexus"] = KmhVersion.Display, ["files"] = manifest }.ToString());
            return (files, bytes);
        }

        // Full backups and settings-only ones are listed apart, so a run of settings backups never hides the world backups.
        private const int ListFull = 10, ListSettings = 5;

        public static int Restore(string dir, SetupIo io, Dictionary<string, string> opts)
        {
            SetupServer.RefuseIfRunning(dir, opts, "restore a backup");
            string root = BackupDir(dir);
            string[] all = Directory.Exists(root) ? Zips(root).OrderByDescending(TakenAt).ToArray() : Array.Empty<string>();
            if (all.Length == 0) throw new SetupAbort($"There are no setup backups in {Path.GetRelativePath(dir, root)}.");
            io.Title("Restore a backup");
            string pick;
            if (opts.TryGetValue("backup", out string b)) pick = Path.GetFileName(b);
            else
            {
                var kinds = all.Select(f => (file: f, settings: Scope(f) == "configs")).ToList();
                var shown = kinds.Where(k => !k.settings).Take(ListFull).Concat(kinds.Where(k => k.settings).Take(ListSettings))
                                 .OrderByDescending(k => TakenAt(k.file)).ToList();
                var options = shown.Select(k => (Path.GetFileName(k.file),
                    $"{TakenAt(k.file):yyyy-MM-dd HH:mm} UTC  {(k.settings ? "settings only               " : "world, players and settings")}  {Path.GetFileName(k.file)}")).ToArray();
                if (all.Length > shown.Count)
                    io.Info($"{all.Length - shown.Count} older backup(s) are not listed; restore one with --backup <name> (they are in {Path.GetRelativePath(dir, root)}).");
                pick = io.Choice("restore.backup", "Which backup?", options, options[0].Item1);
            }
            string zipPath = Path.Combine(root, pick);
            if (!File.Exists(zipPath)) throw new SetupAbort($"No backup named {pick}.");
            UsedThisRun.Add(zipPath);
            (JObject meta, List<string> entries) = VerifyBackup(zipPath, io);
            bool configs = (string)meta["scope"] == "configs";
            io.Warn(configs
                ? "Restoring puts back the settings in this backup. The settings there now are saved in a backup first."
                : "Restoring replaces the world, players and settings with the backup's. What is there now is moved aside, not deleted.");
            if (!io.YesNo("restore.confirm", $"Restore {pick}?", false)) { io.Say("Nothing was changed."); return 0; }
            if (configs)
            {
                string undo = Backup(dir, io, "before-restore", opts, configsOnly: true);
                try { Extract(zipPath, entries, dir); }
                catch (Exception ex)
                {
                    string name = Path.GetFileName(undo);
                    try
                    {
                        List<string> had = VerifyBackup(undo, io).entries;
                        Extract(undo, had, dir);
                        MoveAsideNew(dir, entries.Except(had, SetupServer.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal));
                    }
                    catch (Exception again)
                    {
                        SecureSecrets(dir);
                        throw new SetupAbort($"The restore failed part-way ({ex.Message}) and putting the settings back failed too ({again.Message}). Restore {name} with 'setup restore' once the cause is fixed.");
                    }
                    SecureSecrets(dir);
                    throw new SetupAbort($"The restore failed part-way ({ex.Message}); the settings it started from were put back from {name}.");
                }
                io.Ok($"settings restored from {pick}");
            }
            else
            {
                string parked = RestoreData(dir, zipPath, entries, io);
                io.Ok($"restored {pick}");
                io.Info($"What was there before is in {Path.GetRelativePath(dir, parked)}.");
            }
            SecureSecrets(dir);
            return 0;
        }

        // Files a failed settings restore created where there were none: moved aside, so the folder is as it was.
        private static void MoveAsideNew(string dir, IEnumerable<string> created)
        {
            string aside = Path.Combine(BackupDir(dir), $"replaced-{DateTime.UtcNow:yyyyMMdd-HHmmss}-failed-restore");
            foreach (string rel in created)
            {
                string f = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(f)) continue;
                UsedThisRun.Add(aside);
                MoveFile(f, Path.Combine(aside, rel.Replace('/', Path.DirectorySeparatorChar)));
            }
        }

        // The timestamp in the name orders backups; the label only says why one was taken.
        private static DateTime TakenAt(string path)
        {
            var m = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(path), @"\d{8}-\d{6}");
            return m.Success && DateTime.TryParseExact(m.Value, "yyyyMMdd-HHmmss", null,
                       System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out DateTime t)
                ? t : File.GetLastWriteTimeUtc(path);
        }

        private static IEnumerable<string> Zips(string root) =>
            Directory.GetFiles(root, "colony-nexus-*.zip").Where(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

        // "data", "configs", or null when the zip or its list cannot be read.
        private static string Scope(string zipPath)
        {
            try
            {
                using ZipArchive z = ZipFile.OpenRead(zipPath);
                ZipArchiveEntry m = z.GetEntry("colony-nexus-backup.json");
                if (m == null) return null;
                using var r = new StreamReader(m.Open());
                return (string)JObject.Parse(r.ReadToEnd())["scope"];
            }
            catch { return null; }
        }

        private static (JObject meta, List<string> entries) VerifyBackup(string zipPath, SetupIo io)
        {
            using ZipArchive z = ZipFile.OpenRead(zipPath);
            ZipArchiveEntry m = z.GetEntry("colony-nexus-backup.json") ?? throw new SetupAbort("That backup has no list of its files, so setup cannot check it.");
            JObject meta;
            using (var r = new StreamReader(m.Open())) meta = JObject.Parse(r.ReadToEnd());
            var entries = new List<string>();
            foreach (JObject f in (JArray)meta["files"])
            {
                string rel = (string)f["file"];
                if (!SafeRelative(rel) || !InDataFolder(rel)) throw new SetupAbort($"The backup lists an unsafe path ({rel}); it was not restored.");
                ZipArchiveEntry e = z.GetEntry(rel) ?? throw new SetupAbort($"The backup is missing {rel}; it was not restored.");
                using var sha = SHA256.Create();
                using Stream s = e.Open();
                if (Convert.ToHexString(sha.ComputeHash(s)).ToLowerInvariant() != (string)f["sha256"]) throw new SetupAbort($"{rel} in the backup is damaged; it was not restored.");
                entries.Add(rel);
            }
            io.Ok($"backup verified ({entries.Count} files, taken {meta["created_utc"]} with Colony Nexus {meta["colony_nexus"]})");
            return (meta, entries);
        }

        internal static bool SafeRelative(string rel) =>
            // ":" is a drive or an NTFS stream, neither of which a package path names.
            !string.IsNullOrEmpty(rel) && !Path.IsPathRooted(rel) && rel.IndexOf(':') < 0 && !rel.Split('/', '\\').Any(s => s == ".." || s == ".");

        // The last word on a write: whatever a path says, the file it names lands inside the folder.
        internal static string Inside(string root, string rel)
        {
            string to = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
            string top = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!to.StartsWith(top, SetupServer.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new SetupAbort($"The path {rel} would land outside {root}; nothing was written there.");
            return to;
        }

        private static bool InDataFolder(string rel) =>
            SetupServer.DataFolders.Contains(rel.Split('/')[0], StringComparer.OrdinalIgnoreCase);

        // Only what the manifest lists and verified, never an entry added to the zip afterwards.
        private static void Extract(string zipPath, List<string> entries, string dir)
        {
            using ZipArchive z = ZipFile.OpenRead(zipPath);
            foreach (string rel in entries)
            {
                string to = Inside(dir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                z.GetEntry(rel).ExtractToFile(to, overwrite: true);
            }
        }

        // Moves the data folders aside, extracts the backup, then applies the server's own restore rules. Any failure
        // puts everything back as it was, so the world is never left live beside a missing KMH-Data.
        private static string RestoreData(string dir, string zipPath, List<string> entries, SetupIo io)
        {
            string parked = Park(dir);
            try
            {
                Extract(zipPath, entries, dir);
                SetupFault.At("restore-extract");
                KeepLiveRecords(dir, parked, Path.GetFileName(zipPath));
            }
            catch (Exception ex)
            {
                Unpark(dir, parked, ex);
                throw new SetupAbort($"The restore failed ({ex.GetType().Name}: {ex.Message}); the data that was there is back in place.");
            }
            CarryExcluded(dir, parked, io);
            return parked;
        }

        // What no backup holds rides across from the data moved aside, as in the server's own restore; best effort,
        // after the swap, so a failure here never undoes the restore.
        internal static void CarryExcluded(string dir, string parked, SetupIo io)
        {
            string live = Path.Combine(parked, Persistence.KmhDataPaths.FolderName), restored = Path.Combine(dir, Persistence.KmhDataPaths.FolderName);
            if (!Directory.Exists(live) || !Directory.Exists(restored)) return;
            foreach (string entry in Directory.GetDirectories(live))
            {
                if (!Persistence.KmhDataBackup.SurvivesRestore(live, entry)) continue;
                try { MergeMove(entry, Path.Combine(restored, Path.GetFileName(entry))); }
                catch (Exception ex) { io?.Warn($"{Path.GetFileName(entry)} stayed in {Path.GetRelativePath(dir, entry)} ({ex.Message}); move it into KMH-Data by hand if you need it."); }
            }
        }

        // Never overwrites: a file an older backup put back wins over the moved-aside copy.
        private static void MergeMove(string src, string dst)
        {
            if (!Directory.Exists(dst)) { Directory.Move(src, dst); return; }
            foreach (string f in Directory.GetFiles(src))
            {
                string to = Path.Combine(dst, Path.GetFileName(f));
                if (!File.Exists(to)) File.Move(f, to);
            }
            foreach (string d in Directory.GetDirectories(src)) MergeMove(d, Path.Combine(dst, Path.GetFileName(d)));
        }

        private static string Park(string dir)
        {
            string parked = Path.Combine(BackupDir(dir), $"replaced-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
            Directory.CreateDirectory(parked);
            UsedThisRun.Add(parked);
            var moved = new List<string>();
            foreach (string folder in SetupServer.DataFolders)
            {
                string src = Path.Combine(dir, folder);
                if (!Directory.Exists(src)) continue;
                try
                {
                    if (moved.Count > 0) SetupFault.At("park-move");
                    Directory.Move(src, Path.Combine(parked, folder));
                    moved.Add(folder);
                }
                catch (Exception ex)
                {
                    var stuck = new List<string>();
                    foreach (string back in moved)
                        try { SetupFault.At("park-move-back"); Directory.Move(Path.Combine(parked, back), Path.Combine(dir, back)); }
                        catch { stuck.Add(back); }
                    if (stuck.Count > 0)
                        throw new SetupAbort($"Could not move {folder} aside ({ex.Message}), and {Names(stuck)} could not be moved back: " +
                                             $"{(stuck.Count == 1 ? "it is" : "they are")} in {parked}. Move {(stuck.Count == 1 ? "it" : "them")} back into {dir} by hand before you start the server.");
                    throw new SetupAbort($"Could not move {folder} aside ({ex.Message}). Nothing was changed; close any program using that folder and try again.");
                }
            }
            return parked;
        }

        private static string Names(List<string> n) => n.Count == 1 ? n[0] : string.Join(", ", n.Take(n.Count - 1)) + " and " + n[^1];

        // Everything live after a failed restore came from it (Park moved every data folder away), so it goes aside too.
        private static void Unpark(string dir, string parked, Exception cause)
        {
            string failed = parked + "-failed-restore";
            var stuck = new List<string>();
            foreach (string folder in SetupServer.DataFolders)
            {
                string live = Path.Combine(dir, folder), kept = Path.Combine(parked, folder);
                try
                {
                    SetupFault.At("unpark");
                    if (Directory.Exists(live)) { Directory.CreateDirectory(failed); UsedThisRun.Add(failed); Directory.Move(live, Path.Combine(failed, folder)); }
                    if (Directory.Exists(kept)) Directory.Move(kept, live);
                }
                catch { if (Directory.Exists(kept)) stuck.Add(folder); }
            }
            if (stuck.Count > 0)
                throw new SetupAbort($"The restore failed ({cause.Message}), and {Names(stuck)} could not be put back: the data from before the restore is in {parked}. " +
                                     $"Move {(stuck.Count == 1 ? "it" : "them")} back into {dir} by hand before you start the server{(Directory.Exists(failed) ? $"; the half-restored files are in {failed}" : "")}.");
        }

        // The same rules as the server's own restore: live bans and freezes stay, ledger and history lines written after
        // the backup stay, and the next start bumps the data generation so ids issued against the replaced data miss.
        private static void KeepLiveRecords(string dir, string parked, string backupName)
        {
            string live = Path.Combine(parked, "KMH-Data"), restored = Path.Combine(dir, "KMH-Data");
            if (!Directory.Exists(live)) return;
            Directory.CreateDirectory(restored);
            // Relative names: the server's absolute paths go through RimWorld Together, which setup runs without.
            foreach (string rel in Persistence.KmhDataPaths.SanctionRelative)
            {
                string from = Path.Combine(live, rel);
                if (!File.Exists(from)) continue;
                string to = Path.Combine(restored, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                File.Copy(from, to, overwrite: true);
            }
            foreach (string records in new[] { Persistence.KmhDataPaths.LedgerDirName, Persistence.KmhHistory.DirName })
                Persistence.KmhDataBackup.KeepRecords(Path.Combine(live, records), live, restored);
            File.WriteAllText(Path.Combine(restored, Persistence.KmhDataBackup.RestoredMarkerName), backupName);
        }

        private static void SecureSecrets(string dir)
        {
            if (SetupServer.Windows) return;
            string identity = Path.Combine(dir, "KMH-Data", "Identity");
            if (Directory.Exists(identity))
                foreach (string f in Directory.EnumerateFiles(identity, "*", SearchOption.AllDirectories))
                    if (Features.Global.KmhServerKey.IsKeyFile(f)) Features.Global.KmhServerKey.Restrict(f);
            foreach (string f in new[] { SetupServer.KmhConfigPath(dir, "Discord"), SetupServer.RwtConfig(dir, "PasswordConfig.json") })
                if (File.Exists(f)) File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        // Retention, run after a setup run that wrote a backup or moved data aside: the 5 newest automatic backups (any
        // kind) and the 2 newest moved-aside folders stay, and so do manual backups, anything this run wrote or restored
        // from, anything the rollback marker or setup journal names, and the newest full backup. Unfinished .part files
        // older than a day go too. Update program files (update-*) and staging folders are left to their own steps.
        public const int KeepAutomatic = 5, KeepParked = 2;

        public static void Prune(string dir, SetupIo io)
        {
            string root = BackupDir(dir);
            if (!Directory.Exists(root)) return;
            var keep = new HashSet<string>(UsedThisRun.Select(Path.GetFileName), StringComparer.OrdinalIgnoreCase);
            foreach (string named in new[] { MarkerName, SetupMain.JournalName })
                try
                {
                    string p = Path.Combine(dir, named);
                    if (File.Exists(p))
                        foreach (JValue v in JObject.Parse(File.ReadAllText(p)).Descendants().OfType<JValue>().Where(v => v.Type == JTokenType.String))
                            keep.Add(Path.GetFileName(((string)v).TrimEnd('/', '\\')));
                }
                catch { }

            var zips = Zips(root).Select(f => (file: f, scope: Scope(f))).OrderByDescending(z => TakenAt(z.file)).ToList();
            string newestFull = zips.FirstOrDefault(z => z.scope == "data").file;
            if (newestFull != null) keep.Add(Path.GetFileName(newestFull));
            // A zip whose list cannot be read is never counted or removed: setup cannot tell what it holds.
            var automatic = zips.Where(z => z.scope != null && !Path.GetFileName(z.file).StartsWith("colony-nexus-manual-", StringComparison.Ordinal)).Select(z => z.file);
            var parked = Directory.GetDirectories(root).Where(d => Path.GetFileName(d) is string n && (n.StartsWith("replaced-", StringComparison.Ordinal)
                                                               || n.StartsWith("rollback-", StringComparison.Ordinal) && n.EndsWith("-removed", StringComparison.Ordinal)))
                                     .OrderByDescending(TakenAt);
            var drop = automatic.Skip(KeepAutomatic).Concat(parked.Skip(KeepParked)).Where(p => !keep.Contains(Path.GetFileName(p)))
                .Concat(Directory.GetFiles(root, "*.part").Where(f => f.EndsWith(".zip.part", StringComparison.OrdinalIgnoreCase)
                                                                   && !keep.Contains(Path.GetFileName(f)) && File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-1)))
                .ToList();
            if (drop.Count == 0) return;
            io.Say();
            io.Info($"Old setup backups removed (setup keeps its {KeepAutomatic} newest automatic backups, {KeepParked} newest moved-aside folders, the newest full backup and every 'setup backup'):");
            foreach (string p in drop)
            {
                try
                {
                    if (Directory.Exists(p)) Directory.Delete(p, recursive: true); else File.Delete(p);
                    io.Info($"  {Path.GetRelativePath(dir, p)}");
                }
                catch (Exception ex) { io.Warn($"could not remove old {Path.GetRelativePath(dir, p)} ({ex.Message})"); }
            }
        }

        // Program files are everything except data, backups, logs, RWT's own files and the owner's extensions and tools.
        internal static bool IsProgramFile(string dir, string path)
        {
            string rel = Path.GetRelativePath(dir, path).Replace('\\', '/');
            string top = rel.Split('/')[0];
            if (SetupServer.DataFolders.Contains(top, StringComparer.OrdinalIgnoreCase)) return false;
            if (top is "KMH-Data-Backups" or "Logs" or ".rwt-runtime" or "Backups" or "kmh-extensions") return false;
            if (rel.StartsWith(".colony-nexus", StringComparison.Ordinal)) return false;
            string file = Path.GetFileName(rel);
            return !file.StartsWith("RTServer", StringComparison.Ordinal) && !file.StartsWith("GameServer", StringComparison.Ordinal);
        }

        private static JObject ReadMarker(string dir)
        {
            try { string p = Path.Combine(dir, MarkerName); return File.Exists(p) ? JObject.Parse(File.ReadAllText(p)) : null; }
            catch { return null; }
        }

        private static void WriteMarker(string dir, JObject m) => SetupServer.WriteJson(Path.Combine(dir, MarkerName), m, keepBackup: false);

        public static int Update(string dir, SetupIo io, Dictionary<string, string> opts)
        {
            if (!SetupChecks.HasServer(dir) && !File.Exists(Path.Combine(dir, SetupServer.AddonExe)))
                throw new SetupAbort("There is no server in this folder to update. Choose 'Create a new server'.");
            SetupServer.RefuseIfRunning(dir, opts, "update it");
            string path = opts.TryGetValue("package", out string p) ? p : io.Ask("update.package", "Path of the new Colony Nexus server zip", "");
            io.Title("Update - checking the package");
            SetupPackage pkg = SetupPackage.Load(path, opts, io);
            string version = pkg.Version;
            string installed = InstalledVersion(dir);
            JObject mk = ReadMarker(dir);
            bool unfinished = mk != null && (bool?)mk["complete"] == false;
            bool resuming = unfinished && (string)mk["to"] == version && ((string)mk["package_sha256"] ?? pkg.Sha256) == pkg.Sha256;
            if (unfinished && !resuming)
                throw new SetupAbort($"An update to Colony Nexus {mk["to"]} did not finish here. Run that update again with the same package, or 'setup rollback', before installing {pkg.Name}.");

            if (!resuming && installed == version)
            {
                JObject j = SetupMain.ReadJournal(dir);
                bool unfinishedNew = j != null && (string)j["mode"] == "new" && !((string)j["state"]).StartsWith("done", StringComparison.Ordinal);
                if (unfinishedNew || !File.Exists(SetupServer.RwtConfig(dir, "ServerConfig.json")))
                {
                    io.Info("Colony Nexus is unpacked here but the server was never set up: continuing with a new server.");
                    return SetupMain.NewServer(dir, io, opts);
                }
                io.Ok($"this server already runs Colony Nexus {version}; nothing to update");
                io.Info("To check it or change settings: KMHServerAddon setup check / setup configure");
                return 0;
            }

            if (resuming) io.Warn($"An update to {version} stopped part-way; setup finishes it (the backup taken then is kept).");
            else
            {
                io.Info(installed switch
                {
                    "none" => "This folder has a RimWorld Together server without Colony Nexus: setup adds Colony Nexus beside it.",
                    "unknown" => "This server runs a Colony Nexus build whose version setup cannot read.",
                    _ => $"This server runs Colony Nexus {installed}.",
                });
                if (CompareVersions(version, installed) < 0
                    && !io.YesNo("update.downgrade", $"{version} is OLDER than {installed}: it may refuse to start on data a newer version wrote. To undo an update use 'setup rollback'. Install it anyway?", false))
                { io.Say("Nothing was changed."); return 0; }
                StopIfUnsettled(dir, io, version, "update", "install it");
                // Colony Nexus has never written its settings here: its first start would register with Global by default.
                ServerChoices consent = null;
                if (!File.Exists(SetupServer.KmhConfigPath(dir, "Global")))
                {
                    io.Info("Players sign in with Steam through Colony Nexus Global, so nobody can join until this server is registered there.");
                    io.Info("Registering is private: the server registers with Colony Nexus Global (global.knappe0.games) at its first start and");
                    io.Info("keeps a heartbeat, but is never listed. It also enables Guild Federation.");
                    consent = new ServerChoices { GlobalIdentity = io.YesNo("features.global_identity", "Register this server with Colony Nexus Global (needed for anyone to join)?", true) };
                }
                else if (!SetupChecks.SignInReady(dir))
                    io.Warn("Players now sign in with Steam through Colony Nexus Global, and this server is not registered there: after the update nobody can join until 'kmh global private' is run in its console (private, never listed).");
                io.Info("Before anything changes, setup saves the world, players and settings in one backup.");
                if (!io.YesNo("update.confirm", $"Install Colony Nexus {version} here?", true)) { io.Say("Nothing was changed."); return 0; }
                SetupMain.WriteJournal(dir, "update", "backup");
                io.Title("Update - backing up");
                string dataZip = Backup(dir, io, "before-update", opts);
                PruneEarlierUpdates(dir, mk);
                mk = new JObject
                {
                    ["data_backup"] = Path.GetRelativePath(dir, dataZip),
                    ["replaced_dir"] = Path.GetRelativePath(dir, Path.Combine(BackupDir(dir), $"update-{DateTime.UtcNow:yyyyMMdd-HHmmss}-replaced")),
                    ["package"] = pkg.FullPath, ["package_sha256"] = pkg.Sha256, ["from"] = installed, ["to"] = version,
                    ["utc"] = DateTime.UtcNow.ToString("o"), ["complete"] = false,
                    // Decided before anything is written, so a resumed update cannot mistake its own new files for originals.
                    ["added_files"] = new JArray(ProgramEntries(pkg).Where(rel => !File.Exists(Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar))))),
                };
                WriteMarker(dir, mk);
                if (consent != null) SetupServer.WriteGlobalConsent(dir, consent, io);
            }
            SetupServer.EnsureRwtConfig(dir, io);

            SetupMain.WriteJournal(dir, "update", "replace program files");
            io.Title("Update - installing");
            string replaced = Path.Combine(dir, (string)mk["replaced_dir"]);
            var added = new HashSet<string>((mk["added_files"] as JArray)?.Select(t => (string)t) ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            int written = 0;
            using (ZipArchive z = pkg.Open())
            {
                foreach (ZipArchiveEntry e in z.Entries)
                {
                    if (e.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                    string rel = e.FullName.Replace('\\', '/');
                    if (!SafeRelative(rel)) throw new SetupAbort($"The package contains an unsafe path ({rel}).");
                    string to = Inside(dir, rel);
                    // Colony Nexus's shipped KMH-Data files (notes) are added only where missing: owner data wins.
                    if (string.Equals(rel.Split('/')[0], "KMH-Data", StringComparison.OrdinalIgnoreCase)) { if (!File.Exists(to)) { Directory.CreateDirectory(Path.GetDirectoryName(to)); e.ExtractToFile(to); written++; } continue; }
                    PutProgramFile(to, added.Contains(rel) ? null : Path.Combine(replaced, rel), replaced + "-superseded", rel, t => e.ExtractToFile(t));
                    written++;
                }
            }
            mk["complete"] = true;
            WriteMarker(dir, mk);
            if (!SetupServer.Windows) foreach (string f in new[] { "KMHServerAddon", "createdump" }) SetupRwt.MakeExecutable(Path.Combine(dir, f));
            io.Ok($"{written} files installed from Colony Nexus {version}");
            io.Info("Your world, players, settings and Colony Nexus data were not touched; the next start migrates them if the new version needs it.");

            SetupMain.WriteJournal(dir, "update", "check");
            io.Title("Update - checking");
            int problems = SetupChecks.Verify(dir, io, null, SetupServer.KmhGenerated(dir));
            SetupMain.WriteJournal(dir, "update", "finished", "done");
            io.Say();
            io.Say("Updated. Start the server as usual and watch its first lines.");
            io.Say("To go back to the version you had: KMHServerAddon setup rollback");
            return problems == 0 ? 0 : 3;
        }

        private static IEnumerable<string> ProgramEntries(SetupPackage pkg)
        {
            using ZipArchive z = pkg.Open();
            return z.Entries.Select(e => e.FullName.Replace('\\', '/'))
                .Where(rel => !rel.EndsWith("/", StringComparison.Ordinal) && SafeRelative(rel) && !string.Equals(rel.Split('/')[0], "KMH-Data", StringComparison.OrdinalIgnoreCase)).ToList();
        }

        // Files in use can be renamed but not overwritten, so the old one moves aside first; a failed write moves it back.
        // A file with no original (asidePath null, or already aside on a resumed update) goes to "superseded" instead.
        private static void PutProgramFile(string to, string asidePath, string superseded, string rel, Action<string> write)
        {
            string movedTo = null;
            if (File.Exists(to))
            {
                movedTo = asidePath == null || File.Exists(asidePath) ? Path.Combine(superseded, rel.Replace('/', Path.DirectorySeparatorChar)) : asidePath;
                Directory.CreateDirectory(Path.GetDirectoryName(movedTo));
                File.Move(to, movedTo, overwrite: true);
                SetupFault.At("update-file");
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                write(to);
            }
            catch
            {
                if (movedTo != null && !File.Exists(to)) File.Move(movedTo, to);
                throw;
            }
        }

        // Only the newest update can be rolled back, so earlier updates' moved-aside program files go (never data).
        private static void PruneEarlierUpdates(string dir, JObject previous)
        {
            string root = BackupDir(dir);
            if (!Directory.Exists(root)) return;
            foreach (string old in Directory.GetDirectories(root, "update-*-replaced*"))
                try { Directory.Delete(old, recursive: true); } catch { }
            if (previous != null && (bool?)previous["complete"] == true)
                try { File.Move(Path.Combine(dir, MarkerName), Path.Combine(dir, MarkerName + ".superseded-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"))); } catch { }
        }

        // -1, 0 or 1 by the numeric part ("1.4.0+rel-286" -> 1.4.0); 0 when either cannot be read.
        internal static int CompareVersions(string a, string b)
        {
            static Version Parse(string s) => Version.TryParse((s ?? "").Split('+', '-', ' ')[0], out Version v) ? v : null;
            Version va = Parse(a), vb = Parse(b);
            return va == null || vb == null ? 0 : va.CompareTo(vb);
        }

        public static string InstalledVersion(string dir) => SetupPackage.InstalledVersion(dir);

        // 1.4.0.1 and later read the transfer journal; anything else, a version that cannot be read included, does not.
        internal static bool ReadsTransferJournal(string version)
            => Version.TryParse((version ?? "").Split('+', '-', ' ')[0], out Version v) && v >= new Version(1, 4, 0, 1);

        // Going to a version that does not read the journal leaves what is unsettled there with nobody to deliver it.
        internal static void StopIfUnsettled(string dir, SetupIo io, string target, string action, string verb, string also = null)
        {
            if (ReadsTransferJournal(target)) return;
            int open = Features.Transfers.KmhRwtTransfers.UnsettledIn(dir);
            if (open == 0) return;
            string to = string.IsNullOrEmpty(target) || target == "none" ? "RimWorld Together without Colony Nexus" : $"Colony Nexus {target}";
            io.Warn(open > 0 ? $"{open} gift(s), trade(s) or market payment(s) in this server's transfer journal are not settled yet."
                             : "This server's transfer journal (KMH-Data/Transfers/Rwt.json) could not be read.");
            io.Info($"{to} does not read that journal, so while it runs they are lost: their senders no longer hold them and");
            io.Info($"their receivers never get them. Start the server, let their players load in and play, and {verb} once");
            io.Info("'kmh inspect transfers' lists none." + (also == null ? "" : " " + also));
            if (!io.YesNo(action + ".unsettled", $"{char.ToUpperInvariant(verb[0])}{verb.Substring(1)} anyway and lose them?", false))
                throw new SetupAbort($"Transfers are still unsettled. To {verb} anyway, run 'KMHServerAddon setup {action}' in a terminal and answer yes.");
        }

        public static int Rollback(string dir, SetupIo io, Dictionary<string, string> opts)
        {
            JObject m = ReadMarker(dir) ?? throw new SetupAbort("No update made by setup can be rolled back in this folder.");
            SetupServer.RefuseIfRunning(dir, opts, "roll it back");
            string replaced = Path.Combine(dir, (string)m["replaced_dir"]);
            string data = Path.Combine(dir, (string)m["data_backup"]);
            io.Title($"Roll back from Colony Nexus {m["to"]} to {m["from"]}");
            if (!Directory.Exists(replaced) && !(m["added_files"] is JArray { Count: > 0 }))
                throw new SetupAbort($"The program files saved by that update ({m["replaced_dir"]}) are missing; rollback cannot continue.");
            if ((bool?)m["complete"] == false) io.Warn("That update did not finish; rolling back puts back the files it had replaced so far.");
            else StopIfUnsettled(dir, io, (string)m["from"], "rollback", "roll back",
                "Restoring the data from before the update, if you choose it below, takes back all play since, these included.");
            io.Info("1. the program files go back to the ones the update replaced;");
            io.Info("2. optionally, the world, players and settings go back to the backup taken before the update -");
            io.Info("   needed when the new version already changed the data's format; play since the update is then lost.");
            if (!io.YesNo("rollback.confirm", "Roll back the program files now?", false)) { io.Say("Nothing was changed."); return 0; }

            string removed = Path.Combine(BackupDir(dir), $"rollback-{DateTime.UtcNow:yyyyMMdd-HHmmss}-removed");
            UsedThisRun.Add(removed);
            UsedThisRun.Add(data);
            int restored = 0, moved = 0;
            if (Directory.Exists(replaced))
                foreach (string f in Directory.EnumerateFiles(replaced, "*", SearchOption.AllDirectories).ToList())
                {
                    string rel = Path.GetRelativePath(replaced, f);
                    string target = Path.Combine(dir, rel);
                    if (File.Exists(target)) MoveFile(target, Path.Combine(removed, rel));
                    MoveFile(f, target);
                    restored++;
                }
            if (m["added_files"] is JArray added)
                foreach (string rel in added.Select(t => (string)t).Where(SafeRelative))
                {
                    string from = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(from) || !IsProgramFile(dir, from)) continue;
                    MoveFile(from, Path.Combine(removed, rel.Replace('/', Path.DirectorySeparatorChar)));
                    moved++;
                }
            if (!SetupServer.Windows) SetupRwt.MakeExecutable(Path.Combine(dir, "KMHServerAddon"));
            io.Ok($"{restored} program files restored" + (moved > 0 ? $"; {moved} file(s) only the newer version had moved to {Path.GetRelativePath(dir, removed)}" : ""));

            if (File.Exists(data) && io.YesNo("rollback.data", "Also restore the world, players and settings from before the update?", false))
            {
                (JObject _, List<string> entries) = VerifyBackup(data, io);
                string parked = RestoreData(dir, data, entries, io);
                SecureSecrets(dir);
                io.Ok($"data restored from {Path.GetFileName(data)} (what was there is in {Path.GetRelativePath(dir, parked)})");
            }
            File.Move(Path.Combine(dir, MarkerName), Path.Combine(dir, MarkerName + ".done-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")));
            io.Say("Rolled back. Start the server as usual.");
            return 0;
        }

        private static void MoveFile(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            File.Move(from, to, overwrite: true);
        }
    }
}
