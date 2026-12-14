using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using KMHServerAddon.Diagnostics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Persistence
{
    internal static class JsonFileStore
    {
        private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            Formatting        = Formatting.Indented,
            NullValueHandling = NullValueHandling.Include,
        };

        // For large stores nobody edits by hand: indentation was 30-45% of their bytes and of every save.
        private static readonly JsonSerializerSettings CompactSettings = new JsonSerializerSettings
        {
            Formatting        = Formatting.None,
            NullValueHandling = NullValueHandling.Include,
        };

        // One gate per canonical path, case-insensitive so different casings of the same file still serialize.
        private static readonly ConcurrentDictionary<string, object> SaveGates
            = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        private static readonly System.Text.UTF8Encoding Utf8NoBom = new System.Text.UTF8Encoding(false);

        private static long _saveSequence;
        private static readonly ConcurrentDictionary<string, long> LastWrittenSeq
            = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        // Capture under the store's own lock at snapshot time, or the ticket does not order what it is meant to.
        public static long NextSequence() => System.Threading.Interlocked.Increment(ref _saveSequence);

        // Exposed so a round-trip self-test exercises the real settings rather than a stand-in.
        public static string ToJson<T>(T value) where T : class => JsonConvert.SerializeObject(value, Settings);
        public static T FromJson<T>(string json) where T : class => JsonConvert.DeserializeObject<T>(json, Settings);

        public static bool TryLoad<T>(string path, out T value) where T : class => TryLoad(path, null, out value);

        // Keys that moved between releases: each old key is read into its new place on every load, the old value
        // winning over a default backfilled there, so an owner's setting survives no matter which write comes first.
        public static bool TryLoad<T>(string path, IReadOnlyList<(string From, string To)> moves, out T value) where T : class
        {
            value = null;
            if (string.IsNullOrEmpty(path))      return false;
            if (!File.Exists(path))              return false;

            // A file that cannot be read may be perfectly healthy, so it is never moved aside or written over.
            string json;
            try { json = ReadWithRetry(path); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Unquarantined[path] = 0;
                ServerLog.Error($"Persistence: {Path.GetFileName(path)} could not be READ ({ex.GetType().Name}: {ex.Message}). "
                              + "It was left in place and saving to it is blocked - close whatever holds it, then restart.");
                // The file is intact: a DAMAGED.txt would outlive the lock and ask for a needless restore.
                if (IrreplaceableFor(path) != null) ReadBlocked[path] = ex.GetType().Name;
                return false;
            }

            try
            {
                if (moves != null && moves.Count > 0 && JToken.Parse(json) is JObject doc && ApplyMoves(doc, moves) > 0)
                    json = Util.KmhJsonText.Of(doc);
                value = JsonConvert.DeserializeObject<T>(json, Settings);
                if (value != null) return true;

                // Newtonsoft returns null for 0 bytes or "null" WITHOUT throwing, which would read as "not created yet".
                long size = 0;
                try { size = new FileInfo(path).Length; } catch { }
                ServerLog.Error($"Persistence: {Path.GetFileName(path)} exists but loaded as EMPTY ({size} bytes). " +
                                "Backing it up and starting this file from defaults - if it held live data, restore " +
                                "it from KMH-Data-Backups before players reconnect.");
                NoteDamage(path, TryBackupCorrupt(path), $"it loaded as empty ({size} bytes)");
                return false;
            }
            catch (Exception ex)
            {
                string why = Util.KmhJsonText.SafeError(ex);
                ServerLog.Error($"Persistence: {Path.GetFileName(path)} is CORRUPT and could not be parsed ({why}). " +
                                "Backing it up and starting this file from defaults - your other data is unaffected.");
                NoteDamage(path, TryBackupCorrupt(path), why);
                return false;
            }
        }

        // From/To are dotted paths.
        internal static int ApplyMoves(JObject doc, IReadOnlyList<(string From, string To)> moves)
        {
            int moved = 0;
            foreach ((string from, string to) in moves)
            {
                JToken old = doc.SelectToken(from);
                if (old == null || !(old.Parent is JProperty prop)) continue;
                string[] parts = to.Split('.');
                JObject parent = doc;
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    if (!(parent[parts[i]] is JObject child)) { child = new JObject(); parent[parts[i]] = child; }
                    parent = child;
                }
                parent[parts[parts.Length - 1]] = old.DeepClone();
                prop.Remove();
                moved++;
            }
            return moved;
        }

        // A sharing violation from a backup tool or AV scan usually clears in moments.
        private static string ReadWithRetry(string path)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (ReadFailureForTest?.Invoke(path) == true) throw new IOException("selftest: simulated sharing violation");
                    return File.ReadAllText(path);
                }
                catch (IOException) when (attempt < ReadAttempts && !(ReadFailureForTest?.Invoke(path) ?? false))
                { System.Threading.Thread.Sleep(250); }
            }
        }

        private const int ReadAttempts = 3;

        // True makes a read of that path fail as a held file would, without holding it, and skips the retry wait.
        internal static Func<string, bool> ReadFailureForTest;

        // An irreplaceable store that came up as defaults must not be played on as merely empty, and the next boot would
        // find a clean empty file; so the damage is recorded, and KMH stays non-operational while this file exists.
        internal static string DamageMarkerPath => DamageMarkerOverrideForTest ?? Path.Combine(KmhDataPaths.Folder, "DAMAGED.txt");

        // The self-test can run on a live server, so it points both of these at files of its own.
        internal static string DamageMarkerOverrideForTest;
        internal static Func<string, bool> IrreplaceableOverrideForTest;

        private static readonly ConcurrentDictionary<string, string> ReadBlocked
            = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        internal static void ClearReadBlockedForTest() => ReadBlocked.Clear();

        // For a store read by hand: an intact file or folder this boot could not read, reported as TryLoad reports one.
        internal static void NoteReadBlocked(string path, string why) => ReadBlocked[path] = why ?? "unreadable";

        internal static bool DamageReported(out string why)
        {
            why = null;
            if (!ReadBlocked.IsEmpty)
            {
                why = "KMH-Data could not be read this boot (" + string.Join(", ", System.Linq.Enumerable.Select(ReadBlocked.Keys, Path.GetFileName))
                    + ") - another program holds it open. The file is intact: do NOT restore it; close whatever holds it, then restart";
                return true;
            }
            try { if (!File.Exists(DamageMarkerPath)) return false; } catch { return false; }
            why = DamageNamesLegacyTreasury()
                ? "KMH-Data holds a Treasury.json from an older build beside the vault store - see " + DamageMarkerPath + ". Run '"
                  + LegacyTreasuryCommand + "' (or move that file out of the Treasury folder), then delete DAMAGED.txt and restart. "
                  + "Do NOT restore from backups for this: that undoes what this build saved since"
                : "KMH-Data is damaged - see " + DamageMarkerPath + ". Restore the listed file(s) from KMH-Data-Backups, "
                  + "then delete DAMAGED.txt and restart";
            return true;
        }

        // A downgrade-and-return is no damage a backup mends: restoring loses what the newer build saved since.
        internal const string LegacyTreasuryCommand = "kmh treasury-store import-legacy confirm";

        internal static bool DamageNamesLegacyTreasury()
        {
            try { return File.Exists(DamageMarkerPath) && File.ReadAllText(DamageMarkerPath).Contains(LegacyTreasuryCommand); }
            catch { return false; }
        }

        // Null for a file that rebuilds itself, or one KMH does not track.
        internal static string IrreplaceableLabel(string path)
        {
            if (KmhDataPaths.IsTreasuryStorePath(path)) return "Treasury";
            foreach (KmhDataPaths.DataFile f in KmhDataPaths.KnownDataFiles)
                if (!f.Regenerable && string.Equals(Path.GetFullPath(f.Path), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                    return f.Label;
            return null;
        }

        internal static void NoteStoreDamage(string path, string what) => NoteDamage(path, null, what);

        private static string IrreplaceableFor(string path)
            => IrreplaceableOverrideForTest != null
                ? (IrreplaceableOverrideForTest(path) ? "selftest store" : null)
                : IrreplaceableLabel(path);

        private static void NoteDamage(string path, string movedTo, string what)
        {
            string label = IrreplaceableFor(path);
            if (label == null) return;
            try
            {
                if (!File.Exists(DamageMarkerPath))
                    File.WriteAllText(DamageMarkerPath,
                        "Colony Nexus will not accept player value moves while this file exists.\r\n"
                      + "Restore each file below from KMH-Data-Backups (the newest backup from before the time shown),\r\n"
                      + "unless its line names a console command to run instead; then delete this file and restart the server.\r\n\r\n");
                File.AppendAllText(DamageMarkerPath, $"{DateTime.UtcNow:O}  {label} ({Path.GetFileName(path)}): {what}. "
                                                   + $"The unreadable copy is {(movedTo == null ? "still in place" : Path.GetFileName(movedTo))}.\r\n");
            }
            catch (Exception ex) { ServerLog.Error($"Persistence: could not write {DamageMarkerPath}: {ex.Message}"); }
        }

        // Corrupt bytes are moved aside, never discarded: they are the only copy of whatever the file held.
        private static string TryBackupCorrupt(string path)
        {
            try
            {
                string backup = $"{path}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
                File.Move(path, backup);
                ServerLog.Warn($"Persistence: moved corrupt file aside to {Path.GetFileName(backup)} - recover values from it if needed.");
                return backup;
            }
            catch (Exception ex)
            {
                Unquarantined[path] = 0;
                ServerLog.Error($"Persistence: could not back up corrupt {Path.GetFileName(path)}: {ex.Message}. Saving to it is " +
                                "BLOCKED so the only copy survives - move the file aside by hand and saving resumes on its own.");
                return null;
            }
        }

        // Quarantine failed, so these still hold the only copy - Save refuses rather than overwrite them.
        private static readonly ConcurrentDictionary<string, byte> Unquarantined
            = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        // Returns a reason to fail the write for that path, or null to let it through. Test-only.
        private static Func<string, string> _failWrites;

        internal static IDisposable FailWritesForTest(Func<string, string> reason)
        {
            _failWrites = reason;
            return new Restore();
        }

        private sealed class Restore : IDisposable { public void Dispose() { _failWrites = null; ClearFailureStateForTest(); } }

        // The degraded gate is global, so an injected failure has to leave no trace behind for the next suite.
        internal static void ClearFailureStateForTest()
        {
            SaveFailures.Clear();
            Maintenance.KmhMaintenanceGate.SetPersistenceDegraded(false);
        }

        // Unordered, for low-churn files; strict snapshot ordering passes a ticket captured under the store lock.
        public static bool Save<T>(string path, T value) where T : class
            => Save(path, value, NextSequence());

        // Seeds a default only when the file is absent, so an owner's edited config is never overwritten.
        public static void SaveIfMissing<T>(string path, Func<T> make) where T : class
        {
            if (!File.Exists(path)) Save(path, make());
        }

        public static bool Save<T>(string path, T value, long sequence) where T : class
            => Save(path, value, sequence, Settings);

        // Never for a file whose bytes are compared with a later serialization, which would read every one as changed.
        public static bool SaveCompact<T>(string path, T value, long sequence) where T : class
            => Save(path, value, sequence, CompactSettings);

        private static bool Save<T>(string path, T value, long sequence, JsonSerializerSettings settings) where T : class
        {
            if (string.IsNullOrEmpty(path) || value == null) return false;
            if (GuardsOnlyCopy(path, null)) return false;

            // Serialized outside the per-path lock: it is the slow part and touches no file. A store hands over a deep
            // copy taken under its own lock (KmhDeepCopy), so nothing changes underneath the serializer.
            StoreStats stats = StatsFor(path);
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            string json;
            try { json = JsonConvert.SerializeObject(value, settings); }
            // Counted like a failed write, or nothing retries the store and nothing clears a freeze it caused.
            catch (InvalidOperationException ex)
            {
                // A collection changed mid-serialize: that store passed a live object instead of its snapshot.
                System.Threading.Interlocked.Increment(ref _liveObjectRaces);
                System.Threading.Interlocked.Increment(ref stats.Failures);
                ServerLog.Error($"Persistence: {Path.GetFileName(path)} changed while being written ({ex.Message}) - that store must save a snapshot. This save was skipped.");
                NoteSaveFailed(path, "it changed while being written");
                return false;
            }
            catch (Exception ex)
            {
                System.Threading.Interlocked.Increment(ref stats.Failures);
                ServerLog.Warn($"Persistence: serialize failed for {Path.GetFileName(path)}: {ex.Message}");
                NoteSaveFailed(path, "it could not be serialized");
                return false;
            }
            long serialized = System.Diagnostics.Stopwatch.GetTimestamp();
            stats.NoteSerialize(serialized - started);
            return WriteDurable(path, json, sequence, stats, serialized);
        }

        // For a caller that serialized already, to compare with disk first; written exactly as Save writes.
        public static bool SaveText(string path, string text, long sequence, string healthKey = null)
        {
            if (string.IsNullOrEmpty(path) || text == null) return false;
            if (GuardsOnlyCopy(path, healthKey)) return false;
            return WriteDurable(path, text, sequence, StatsFor(healthKey ?? path), System.Diagnostics.Stopwatch.GetTimestamp(), healthKey);
        }

        // True while a file that could not be quarantined at load is still there; the refusal ends once it is moved
        // aside, or a freeze would outlive the disk problem that caused it.
        private static bool GuardsOnlyCopy(string path, string healthKey)
        {
            if (!Unquarantined.ContainsKey(path)) return false;
            if (File.Exists(path))
            {
                NoteSaveFailed(healthKey ?? path, "the file could not be read or moved aside at load - refusing to overwrite the only copy");
                return true;
            }
            if (Unquarantined.TryRemove(path, out _)) ServerLog.Info($"Persistence: {Path.GetFileName(path)} was moved aside - saving is allowed again.");
            return false;
        }

        public static bool DeleteDurable(string path, string healthKey = null)
        {
            if (string.IsNullOrEmpty(path)) return false;
            object gate = SaveGates.GetOrAdd(path, _ => new object());
            string failure = null;
            lock (gate)
            {
                try
                {
                    string injected = _failWrites?.Invoke(path);
                    if (injected != null) throw new IOException(injected);
                    if (File.Exists(path)) File.Delete(path);
                    LastWrittenSeq.TryRemove(path, out _);
                }
                catch (Exception ex) { failure = ex.Message; }
            }
            if (failure == null) { NoteSaveOk(healthKey ?? path); return true; }
            NoteSaveFailed(healthKey ?? path, failure);
            return false;
        }

        // For content-named files a sweep deleted: one entry per name ever written would otherwise last the whole run.
        // A writer already holding the old gate can only rewrite the same bytes, so dropping it here cannot tear a file.
        internal static void ForgetDeleted(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (!SaveGates.TryGetValue(path, out object gate)) { LastWrittenSeq.TryRemove(path, out _); return; }
            lock (gate)
            {
                if (File.Exists(path)) return;
                LastWrittenSeq.TryRemove(path, out _);
                SaveGates.TryRemove(new KeyValuePair<string, object>(path, gate));
            }
        }

        internal static bool TracksPathForTest(string path) => SaveGates.ContainsKey(path) || LastWrittenSeq.ContainsKey(path);

        // healthKey groups a store's files, so a later write of any of them clears an earlier failure.
        private static bool WriteDurable(string path, string json, long sequence, StoreStats stats, long serialized, string healthKey = null)
        {
            object gate = SaveGates.GetOrAdd(path, _ => new object());
            string failure = null;
            long written = 0;
            lock (gate)
            {
                // A newer snapshot already persisted; letting this older one through would undo it.
                if (LastWrittenSeq.TryGetValue(path, out long last) && sequence <= last)
                {
                    System.Threading.Interlocked.Increment(ref stats.Superseded);
                    return true;
                }
                try
                {
                    // Injected full-disk failure: every value path must survive one, and faking it beats a full disk.
                    string injected = _failWrites?.Invoke(path);
                    if (injected != null) throw new IOException(injected);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    string tmp = path + ".tmp";
                    // On disk before the rename: a rename is atomic, but an OS crash can make it point at bytes the
                    // disk never received, and the file comes back as zeros.
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                    {
                        byte[] bytes = Utf8NoBom.GetBytes(json);
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(flushToDisk: true);
                        written = bytes.Length;
                    }
                    // An OS-level rename, so a crash mid-save never leaves the canonical file half-written or absent.
                    ReplaceFile(tmp, path);
                    LastWrittenSeq[path] = sequence;
                }
                catch (Exception ex) { failure = ex.Message; }
            }

            // Outside the per-path lock, so this never takes a second lock while holding one.
            if (failure == null)
            {
                stats.NoteWrite(System.Diagnostics.Stopwatch.GetTimestamp() - serialized, written);
                NoteSaveOk(healthKey ?? path);
                return true;
            }
            System.Threading.Interlocked.Increment(ref stats.Failures);
            NoteSaveFailed(healthKey ?? path, failure);
            return false;
        }

        // Windows refuses to rename over a file any handle holds open (a backup reading it), unless the rename has POSIX semantics.
        internal static void ReplaceFile(string tmp, string path)
        {
            try { File.Move(tmp, path, overwrite: true); }
            catch (Exception e) when ((e is UnauthorizedAccessException || e is IOException) && OperatingSystem.IsWindows())
            {
                if (!WindowsRename.PosixReplace(tmp, path)) throw;
            }
        }

        private static class WindowsRename
        {
            private const uint Delete = 0x00010000, Synchronize = 0x00100000;
            private const int FileRenameInfoEx = 22;
            private const int ReplaceIfExists = 0x1, PosixSemantics = 0x2;

            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
            private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
                                                                                         FileMode mode, uint flags, IntPtr template);

            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, int infoClass, IntPtr info, uint size);

            internal static bool PosixReplace(string from, string to)
            {
                try
                {
                    string target = Path.GetFullPath(to);
                    using (var h = CreateFileW(Path.GetFullPath(from), Delete | Synchronize, FileShare.ReadWrite | FileShare.Delete,
                                               IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero))
                    {
                        if (h.IsInvalid) return false;
                        // FILE_RENAME_INFO: Flags, RootDirectory, FileNameLength, FileName.
                        int nameAt = IntPtr.Size == 8 ? 20 : 12, nameBytes = target.Length * 2, size = nameAt + nameBytes + 2;
                        IntPtr buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
                        try
                        {
                            for (int i = 0; i < size; i++) System.Runtime.InteropServices.Marshal.WriteByte(buf, i, 0);
                            System.Runtime.InteropServices.Marshal.WriteInt32(buf, 0, ReplaceIfExists | PosixSemantics);
                            System.Runtime.InteropServices.Marshal.WriteInt32(buf, nameAt - 4, nameBytes);
                            System.Runtime.InteropServices.Marshal.Copy(target.ToCharArray(), 0, buf + nameAt, target.Length);
                            return SetFileInformationByHandle(h, FileRenameInfoEx, buf, (uint)size);
                        }
                        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buf); }
                    }
                }
                catch (Exception) { return false; }
            }
        }

        private static long _liveObjectRaces;
        // Saves that failed because a store handed over a live object; must stay 0.
        public static long LiveObjectRaces => System.Threading.Interlocked.Read(ref _liveObjectRaces);

        // Saves, bytes and write time count completed writes only; a caller that serialized its own text has no serialize count.
        internal sealed class StoreStats
        {
            public string File = "";
            public long Saves, Bytes, MaxBytes, Serializes, SerializeTicks, MaxSerializeTicks, WriteTicks, MaxWriteTicks, Failures, Superseded, Coalesced;

            public void NoteSerialize(long ticks)
            {
                System.Threading.Interlocked.Increment(ref Serializes);
                System.Threading.Interlocked.Add(ref SerializeTicks, ticks);
                Max(ref MaxSerializeTicks, ticks);
            }

            public void NoteWrite(long ticks, long bytes)
            {
                System.Threading.Interlocked.Increment(ref Saves);
                System.Threading.Interlocked.Add(ref Bytes, bytes);
                Max(ref MaxBytes, bytes);
                System.Threading.Interlocked.Add(ref WriteTicks, ticks);
                Max(ref MaxWriteTicks, ticks);
            }

            private static void Max(ref long field, long value)
            {
                long seen;
                while (value > (seen = System.Threading.Interlocked.Read(ref field))
                       && System.Threading.Interlocked.CompareExchange(ref field, value, seen) != seen) { }
            }
        }

        private static readonly ConcurrentDictionary<string, StoreStats> Stats
            = new ConcurrentDictionary<string, StoreStats>(StringComparer.OrdinalIgnoreCase);

        internal static StoreStats StatsFor(string path)
            => Stats.GetOrAdd(Path.GetFileName(path) ?? path, name => new StoreStats { File = name });

        // A caller that folds several changes into one write says so, so the count shows what coalescing saved.
        internal static void NoteCoalesced(string path, long requests)
        {
            if (requests > 0) System.Threading.Interlocked.Add(ref StatsFor(path).Coalesced, requests);
        }

        internal static List<StoreStats> StatsSnapshot()
        {
            List<StoreStats> all = new List<StoreStats>(Stats.Values);
            all.Sort((a, b) => (b.SerializeTicks + b.WriteTicks).CompareTo(a.SerializeTicks + a.WriteTicks));
            return all;
        }

        // One dropped save is survivable; a file that keeps failing loses every later change while memory looks fine.
        private const int DegradedAfterConsecutiveFailures = 3;

        private static readonly ConcurrentDictionary<string, int> SaveFailures
            = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public static bool AnyStoreUnwritable => !SaveFailures.IsEmpty && Degraded();

        // Retry on the FIRST failure: the freeze waits for repeats, but a memory-only change is already at risk.
        // Value stores only, as the freeze counts them: a failing status or report file puts no value at risk.
        public static bool AnyStoreUnsaved => AnyStoreToRetry;

        // One line a support report can quote instead of a reader inferring health from scattered retry warnings.
        public static string DescribeHealth()
        {
            int unwritable = 0, unsaved = 0, advisory = 0;
            foreach (KeyValuePair<string, int> kv in SaveFailures)
            {
                if (Advisory(kv.Key)) { advisory++; continue; }
                unsaved++;
                if (kv.Value >= DegradedAfterConsecutiveFailures) unwritable++;
            }
            string stores = unsaved == 0
                ? "Persistence: all stores written"
                : $"Persistence: {unwritable} unwritable, {unsaved} unsaved/retrying";
            return advisory == 0 ? stores : stores + $" ({advisory} status/report/extension file(s) not written)";
        }

        private static bool Degraded()
        {
            foreach (KeyValuePair<string, int> kv in SaveFailures)
                if (kv.Value >= DegradedAfterConsecutiveFailures && !Advisory(kv.Key)) return true;
            return false;
        }

        // The status export, the write probe, extension files and player reports hold no KMH value, so failing one must
        // not freeze the economy; FlushAll writes none of them, so the retry job leaves them to their own next save.
        internal static bool Advisory(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (Path.GetFileName(path).StartsWith(".kmh-selftest", StringComparison.OrdinalIgnoreCase)) return true;
            try
            {
                string full = Path.GetFullPath(path);
                return string.Equals(full, Path.GetFullPath(KmhDataPaths.StatusFile), StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(Path.GetFullPath(KmhDataPaths.ExtensionsDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(Path.GetFullPath(KmhDataPaths.ReportsDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        public static bool AnyStoreToRetry
        {
            get
            {
                foreach (string path in SaveFailures.Keys) if (!Advisory(path)) return true;
                return false;
            }
        }

        private static void NoteSaveOk(string path)
        {
            if (SaveFailures.IsEmpty) return;
            if (!SaveFailures.TryRemove(path, out int failed)) return;
            ServerLog.Info($"Persistence: {Path.GetFileName(path)} saved again after {failed} failed attempt(s).");
            Maintenance.KmhMaintenanceGate.SetPersistenceDegraded(Degraded());
        }

        // Repeats are counted rather than reprinted: a crash loop floods the same console this must be noticed in.
        private static void NoteSaveFailed(string path, string reason)
        {
            string name = Path.GetFileName(path);
            int n = SaveFailures.AddOrUpdate(path, 1, (_, prev) => prev + 1);

            if (n == 1)
                ServerLog.Error($"Persistence: save FAILED for {name} ({reason}). That change exists only in memory and "
                              + "is lost on restart - check free disk space and permissions on KMH-Data.");
            else if (n == DegradedAfterConsecutiveFailures || n % 50 == 0)
                ServerLog.Error($"Persistence: {name} has failed {n} save(s) in a row ({reason}).");

            bool degraded = Degraded();
            Maintenance.KmhMaintenanceGate.SetPersistenceDegraded(degraded);
            if (n == DegradedAfterConsecutiveFailures && degraded
                && Maintenance.MaintenanceConfig.Current.FreezeEconomyOnPersistenceFailure)
                ServerLog.Error("Persistence: refusing value-moving requests until KMH-Data is writable again - a "
                              + "deposit that cannot be saved would vanish on restart. Set "
                              + "FreezeEconomyOnPersistenceFailure=false in Config/Maintenance.json to allow them anyway.");
        }

        public static bool FileHasKey(string path, string key)
        {
            try { return File.Exists(path) && JObject.Parse(File.ReadAllText(path))[key] != null; }
            catch { return false; }
        }

        // Adds only what the file lacks, so every owner-set value survives an upgrade.
        public static int BackfillMissingFields(string path, object defaults)
        {
            if (string.IsNullOrEmpty(path) || defaults == null || !File.Exists(path)) return 0;
            try
            {
                JObject existing = JObject.Parse(File.ReadAllText(path));
                JObject def = JObject.FromObject(defaults, JsonSerializer.Create(Settings));
                List<string> added = new List<string>();
                if (AddMissing(existing, def, "", added))
                {
                    Save(path, existing);
                    ServerLog.Info($"Persistence: added new settings to {Path.GetFileName(path)} (kept your existing values): {string.Join(", ", added)}");
                }
                return added.Count;
            }
            catch (Exception ex)
            {
                ServerLog.Warn($"Persistence: could not update {Path.GetFileName(path)} with new settings: {Util.KmhJsonText.SafeError(ex)}");
                return 0;
            }
        }

        private static bool AddMissing(JObject existing, JObject defaults, string prefix, List<string> added)
        {
            bool changed = false;
            foreach (JProperty p in defaults.Properties())
            {
                JToken cur = existing[p.Name];
                if (cur == null)
                {
                    existing[p.Name] = p.Value.DeepClone();
                    added.Add(prefix + p.Name);
                    changed = true;
                }
                else if (cur.Type == JTokenType.Object && p.Value.Type == JTokenType.Object)
                    changed |= AddMissing((JObject)cur, (JObject)p.Value, prefix + p.Name + ".", added);
            }
            return changed;
        }

        // Pruning an alias discards the owner's value before the migration step that reads it runs.
        // -1 when the pruned file could not be written, so a migration step fails rather than stamp over unpruned keys.
        public static int PruneUnknownFields(string path, object defaults, ICollection<string> aliases = null)
        {
            if (string.IsNullOrEmpty(path) || defaults == null || !File.Exists(path)) return 0;
            try
            {
                string pruned = PruneUnknownJson(File.ReadAllText(path), defaults, aliases, out List<string> removed);
                if (removed.Count > 0)
                {
                    if (!Save(path, JObject.Parse(pruned))) return -1;
                    ServerLog.Info($"Persistence: removed obsolete settings from {Path.GetFileName(path)} (backed up on boot): {string.Join(", ", removed)}");
                }
                return removed.Count;
            }
            catch (Exception ex)
            {
                ServerLog.Warn($"Persistence: could not prune obsolete settings from {Path.GetFileName(path)}: {Util.KmhJsonText.SafeError(ex)}");
                return 0;
            }
        }

        public static string PruneUnknownJson(string json, object defaults, ICollection<string> aliases, out List<string> removed)
        {
            removed = new List<string>();
            JObject existing = JObject.Parse(json);
            JObject schema   = JObject.FromObject(defaults, JsonSerializer.Create(Settings));
            PruneUnknown(existing, schema, "", aliases, removed);
            return existing.ToString();
        }

        // Recurses only where the schema also nests, or a config's free-form dictionary keys read as obsolete settings.
        private static bool PruneUnknown(JObject existing, JObject schema, string prefix, ICollection<string> aliases, List<string> removed)
        {
            bool changed = false;
            foreach (JProperty p in new List<JProperty>(existing.Properties()))
            {
                JToken schemaVal = schema[p.Name];
                if (schemaVal == null)
                {
                    if (aliases != null && aliases.Contains(p.Name)) continue;
                    // An underscore key ("_readme") is an owner note on no DTO; pruning it deletes the shipped instructions.
                    if (p.Name.StartsWith("_", StringComparison.Ordinal)) continue;
                    existing.Remove(p.Name);
                    removed.Add(prefix + p.Name);
                    changed = true;
                }
                else if (p.Value.Type == JTokenType.Object && schemaVal.Type == JTokenType.Object)
                    changed |= PruneUnknown((JObject)p.Value, (JObject)schemaVal, prefix + p.Name + ".", aliases, removed);
            }
            return changed;
        }

        private sealed class WriteProbe { public long Stamp { get; set; } public string Token { get; set; } = ""; }

        public static bool SelfTest(out string detail)
        {
            string path = Path.Combine(KmhDataPaths.Folder, ".kmh-selftest.json");
            try
            {
                WriteProbe sample = new WriteProbe { Stamp = DateTime.UtcNow.Ticks, Token = Guid.NewGuid().ToString("N") };
                if (!Save(path, sample))
                { detail = "could not write a probe file (folder not writable?)"; return false; }
                if (!TryLoad(path, out WriteProbe loaded) || loaded == null || loaded.Token != sample.Token)
                { detail = "wrote a probe but read-back did not match (JSON round-trip failed)"; return false; }
                try { File.Delete(path); } catch { /* leftover probe is harmless */ }
                detail = $"KMH-Data writable, JSON round-trip OK ({KmhDataPaths.Folder})";
                return true;
            }
            catch (Exception ex)
            {
                try { File.Delete(path); } catch { }
                detail = ex.Message;
                return false;
            }
        }
    }
}
