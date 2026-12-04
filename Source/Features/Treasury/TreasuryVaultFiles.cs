using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Features.Treasury.Dto;
using KMHServerAddon.Persistence;
using Newtonsoft.Json;

namespace KMHServerAddon.Features.Treasury
{
    // Tracks which vaults a locked section reached, so a commit compares and writes only those.
    internal sealed class VaultTable : IEnumerable<KeyValuePair<string, TreasurySnapshot>>
    {
        private readonly Dictionary<string, TreasurySnapshot> _map = new Dictionary<string, TreasurySnapshot>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _all;

        public int Count => _map.Count;
        public bool ContainsKey(string key) => _map.ContainsKey(key);
        public IEnumerable<string> Keys => _map.Keys;

        public bool TryGetValue(string key, out TreasurySnapshot v)
        {
            if (!_map.TryGetValue(key, out v)) return false;
            _touched.Add(key);
            return true;
        }

        // Read-only: a vault changed through it is not marked, so its commit would not write it.
        public bool TryPeek(string key, out TreasurySnapshot v) => _map.TryGetValue(key, out v);

        public TreasurySnapshot this[string key]
        {
            get { TreasurySnapshot v = _map[key]; _touched.Add(key); return v; }
            set { _map[key] = value; _touched.Add(key); }
        }

        public bool Remove(string key) { _touched.Add(key); return _map.Remove(key); }
        public void Clear() { _all = true; _map.Clear(); }

        // A walk hands out every vault, so it marks them all; the ReadOnly forms are for loops that never write.
        public Dictionary<string, TreasurySnapshot>.ValueCollection Values { get { _all = true; return _map.Values; } }
        public IEnumerable<TreasurySnapshot> ReadOnlyValues => _map.Values;
        public IEnumerable<KeyValuePair<string, TreasurySnapshot>> ReadOnlyPairs => _map;
        public IEnumerator<KeyValuePair<string, TreasurySnapshot>> GetEnumerator() { _all = true; return _map.GetEnumerator(); }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        internal TreasurySnapshot Peek(string key) => _map.TryGetValue(key, out TreasurySnapshot v) ? v : null;

        // Null means every vault.
        internal List<string> TakeTouched()
        {
            List<string> keys = _all ? null : new List<string>(_touched);
            _touched.Clear();
            _all = false;
            return keys;
        }

        internal void Retouch(List<string> keys)
        {
            if (keys == null) _all = true;
            else foreach (string k in keys) _touched.Add(k);
        }
    }

    // One file per vault, each saved blob once by its content, and a journal for a commit spanning files.
    // Called under the treasury lock, except Prestage.
    internal static class TreasuryVaultFiles
    {
        internal const int Format = 2;
        internal const string BlobToken = "blob:sha256:";
        internal const string MetaName = "TreasuryMeta.json";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private static string Health => Path.Combine(KmhDataPaths.TreasuryDir, "Treasury store");

        internal sealed class VaultFile
        {
            [JsonProperty("format")] public int Format { get; set; }
            [JsonProperty("vault")]  public TreasurySnapshot Vault { get; set; }
        }

        internal sealed class JournalFile
        {
            [JsonProperty("format")]  public int Format { get; set; }
            [JsonProperty("entries")] public List<JournalEntry> Entries { get; set; } = new List<JournalEntry>();
        }

        // Path is relative to the treasury folder; Text null deletes the file.
        internal sealed class JournalEntry
        {
            [JsonProperty("path")] public string Path { get; set; }
            [JsonProperty("text")] public string Text { get; set; }
        }

        private sealed class Written { public string File; public string Hash; }

        private static readonly Dictionary<string, Written> _written = new Dictionary<string, Written>(StringComparer.OrdinalIgnoreCase);
        private static string _metaHash;
        private static readonly HashSet<string> _blobsOnDisk = new HashSet<string>(StringComparer.Ordinal);
        private static ConditionalWeakTable<string, string> _hashes = new ConditionalWeakTable<string, string>();
        // Unresolved tokens stay verbatim, so a save never turns one into a blob of its own text.
        private static ConditionalWeakTable<string, object> _unresolved = new ConditionalWeakTable<string, object>();
        private static readonly object Marker = new object();
        // A journal on disk not yet fully applied, and the vaults it names.
        private static bool _journalOpen;
        private static readonly HashSet<string> _retry = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static bool _retryMeta;
        private static long _savedTotal;
        private static readonly Dictionary<string, long> _savedByVault = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        internal static long SavedCharsTotal => _savedTotal;
        internal static int SerializedLastForTest, WroteLastForTest;

        internal static List<(string Key, long Chars)> LargestSaved(int n)
            => _savedByVault.OrderByDescending(kv => kv.Value).Take(n).Select(kv => (kv.Key, kv.Value)).ToList();
        internal static bool JournalOpen => _journalOpen;

        // Charged per stack for what it keeps beside its blob, so a vault of tiny stacks is bounded too.
        internal const int SavedCharsPerStack = 256;

        internal static long SavedCharsOf(IEnumerable<Items.KmhThingPayload> payloads)
        {
            long n = 0;
            if (payloads != null)
                foreach (Items.KmhThingPayload p in payloads)
                    if (p != null) n += SavedCharsPerStack + (p.ScribeXml?.Length ?? 0);
            return n;
        }

        internal static long SavedCharsOf(TreasurySnapshot v)
        {
            long n = 0;
            foreach (List<Items.KmhThingPayload> list in PayloadLists(v)) n += SavedCharsOf(list);
            return n;
        }

        internal static IEnumerable<List<Items.KmhThingPayload>> PayloadLists(TreasurySnapshot v)
        {
            if (v == null) yield break;
            if (v.ItemPayloads != null) yield return v.ItemPayloads;
            if (v.PendingDeposits != null) foreach (PendingDeposit d in v.PendingDeposits) if (d?.Payloads != null) yield return d.Payloads;
            if (v.CommittedDeposits != null) foreach (PendingDeposit d in v.CommittedDeposits) if (d?.Payloads != null) yield return d.Payloads;
            if (v.PendingTakes != null) foreach (PendingTake t in v.PendingTakes) if (t?.Payloads != null) yield return t.Payloads;
        }

        // Hashed once per string: a deep copy shares the string, so an unchanged blob is never hashed again.
        internal static string HashOf(string text) => _hashes.GetValue(text, t => Hex(SHA256.HashData(Utf8.GetBytes(t))));

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        internal static string BlobPath(string hash) => Path.Combine(KmhDataPaths.TreasuryBlobDir, hash.Substring(0, 2), hash + ".xml");

        // Readable slug for hand repair; hashing the key as the dictionary compares it keeps the name unique.
        internal static string FileFor(string ownerKey)
        {
            var slug = new StringBuilder();
            foreach (char c in (ownerKey ?? "").ToLowerInvariant())
            {
                if (slug.Length >= 40) break;
                slug.Append((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ? c : '-');
            }
            string hash = Hex(SHA256.HashData(Utf8.GetBytes((ownerKey ?? "").ToUpperInvariant()))).Substring(0, 16);
            return slug.ToString().Trim('-') + "." + hash + ".json";
        }

        private static string VaultRel(string file) => "Vaults/" + file;

        private static string FullOf(string rel)
        {
            string root = Path.GetFullPath(KmhDataPaths.TreasuryDir);
            string full = Path.GetFullPath(Path.Combine(root, rel ?? ""));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !KmhDataPaths.IsTreasuryStorePath(full))
                throw new InvalidDataException($"journal entry '{rel}' is outside the vault store");
            return full;
        }

        private static string Serialize(TreasurySnapshot live, List<(string Hash, string Text)> newBlobs)
        {
            TreasurySnapshot copy = KmhDeepCopy.Of(live);
            copy.CanDeposit = false;
            copy.CanWithdraw = false;
            foreach (List<Items.KmhThingPayload> list in PayloadLists(copy))
                foreach (Items.KmhThingPayload p in list)
                {
                    string blob = p?.ScribeXml;
                    if (string.IsNullOrEmpty(blob) || _unresolved.TryGetValue(blob, out _)) continue;
                    string hash = HashOf(blob);
                    if (!_blobsOnDisk.Contains(hash)) newBlobs.Add((hash, blob));
                    p.ScribeXml = BlobToken + hash;
                }
            return JsonFileStore.ToJson(new VaultFile { Format = Format, Vault = copy });
        }

        private static string HashText(string text) => Hex(SHA256.HashData(Utf8.GetBytes(text)));

        // Outside the treasury lock, so a deposit's blobs are written on the depositor's time, not everyone's.
        internal static void Prestage(IEnumerable<Items.KmhThingPayload> payloads)
        {
            if (payloads == null) return;
            foreach (Items.KmhThingPayload p in payloads)
            {
                string blob = p?.ScribeXml;
                if (string.IsNullOrEmpty(blob)) continue;
                string path = BlobPath(HashOf(blob));
                if (!File.Exists(path)) JsonFileStore.SaveText(path, blob, JsonFileStore.NextSequence(), Health);
            }
        }

        internal static bool PersistLocked(VaultTable vaults, List<string> keys, string metaJson, out string error)
            => PersistLocked(vaults, keys, metaJson, out error, out _);

        // keys: the vaults to compare, null for all. A durable journal counts as written; replay finishes it.
        internal static bool PersistLocked(VaultTable vaults, List<string> keys, string metaJson, out string error, out List<string> wrote)
        {
            error = null;
            wrote = new List<string>();
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (keys == null) { foreach (string k in vaults.Keys) candidates.Add(k); foreach (string k in _written.Keys) candidates.Add(k); }
            else foreach (string k in keys) if (k != null) candidates.Add(k);
            foreach (string k in _retry) candidates.Add(k);

            var entries = new List<JournalEntry>();
            var applied = new List<(string Key, Written W)>();
            var removed = new List<string>();
            var newBlobs = new List<(string Hash, string Text)>();
            var savedNow = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            SerializedLastForTest = 0; WroteLastForTest = 0;

            foreach (string key in candidates)
            {
                TreasurySnapshot v = vaults.Peek(key);
                _written.TryGetValue(key, out Written was);
                if (v == null)
                {
                    if (was == null) continue;
                    entries.Add(new JournalEntry { Path = VaultRel(was.File), Text = null });
                    removed.Add(key);
                    continue;
                }
                string text = Serialize(v, newBlobs);
                SerializedLastForTest++;
                string hash = HashText(text);
                savedNow[v.OwnerKey ?? key] = SavedCharsOf(v);
                string file = FileFor(v.OwnerKey ?? key);
                if (was != null && was.Hash == hash && was.File == file && !_retry.Contains(key)) continue;
                entries.Add(new JournalEntry { Path = VaultRel(file), Text = text });
                if (was != null && was.File != file) entries.Add(new JournalEntry { Path = VaultRel(was.File), Text = null });
                applied.Add((v.OwnerKey ?? key, new Written { File = file, Hash = hash }));
            }

            string metaHash = metaJson == null ? null : HashText(metaJson);
            bool metaChanged = metaJson != null && (metaHash != _metaHash || _retryMeta);
            // Last, so a store being created or migrated is marked complete only once every vault is down.
            if (metaChanged) entries.Add(new JournalEntry { Path = MetaName, Text = metaJson });

            if (entries.Count == 0) { NoteSaved(savedNow); return true; }
            WroteLastForTest = entries.Count;
            foreach ((string k, _) in applied) wrote.Add(k);
            wrote.AddRange(removed);

            if (!WriteBlobs(newBlobs, out error)) return false;

            if (entries.Count == 1 && !_journalOpen)
            {
                if (!Apply(entries[0], out error)) return false;
            }
            else
            {
                var journal = new JournalFile { Format = Format, Entries = entries };
                if (!JsonFileStore.SaveText(KmhDataPaths.TreasuryJournalFile, JsonFileStore.ToJson(journal), JsonFileStore.NextSequence(), Health))
                { error = "the treasury journal could not be written"; return false; }
                _journalOpen = true;
                foreach ((string k, _) in applied) _retry.Add(k);
                foreach (string k in removed) _retry.Add(k);
                if (metaChanged) _retryMeta = true;
                foreach (JournalEntry e in entries)
                    if (!Apply(e, out error))
                    {
                        // The journal holds the change, so it stands; the next commit rewrites these from memory first.
                        ServerLog.Error($"Treasury: a commit is in the journal but not yet in every vault file ({error}) - the next commit or boot finishes it.");
                        Maintenance.KmhMaintenanceGate.SetPersistenceDegraded(true);
                        Remember(applied, removed, metaChanged ? metaHash : null, savedNow, keepRetry: true);
                        return true;
                    }
                if (!JsonFileStore.DeleteDurable(KmhDataPaths.TreasuryJournalFile, Health))
                {
                    Remember(applied, removed, metaChanged ? metaHash : null, savedNow, keepRetry: true);
                    return true;
                }
                _journalOpen = false;
            }
            Remember(applied, removed, metaChanged ? metaHash : null, savedNow, keepRetry: false);
            return true;
        }

        private static void Remember(List<(string Key, Written W)> applied, List<string> removed, string metaHash,
                                     Dictionary<string, long> savedNow, bool keepRetry)
        {
            foreach ((string k, Written w) in applied) _written[k] = w;
            // A delete still pending keeps its record, or the next commit forgets it and the vault reloads.
            foreach (string k in removed) { if (!keepRetry) _written.Remove(k); savedNow[k] = 0; }
            if (metaHash != null) _metaHash = metaHash;
            if (!keepRetry) { _retry.Clear(); _retryMeta = false; }
            NoteSaved(savedNow);
        }

        private static void NoteSaved(Dictionary<string, long> savedNow)
        {
            foreach (KeyValuePair<string, long> kv in savedNow)
            {
                _savedByVault.TryGetValue(kv.Key, out long old);
                _savedTotal += kv.Value - old;
                if (kv.Value == 0) _savedByVault.Remove(kv.Key); else _savedByVault[kv.Key] = kv.Value;
            }
        }

        private static bool Apply(JournalEntry e, out string error)
        {
            error = null;
            string full;
            try { full = FullOf(e.Path); }
            catch (Exception ex) { error = ex.Message; return false; }
            bool ok = e.Text == null ? JsonFileStore.DeleteDurable(full, Health) : JsonFileStore.SaveText(full, e.Text, JsonFileStore.NextSequence(), Health);
            if (!ok) error = $"{e.Path} could not be {(e.Text == null ? "deleted" : "written")}";
            return ok;
        }

        // Before anything that names them: a blob without a vault is litter, a vault without its blob is a lost item.
        private static bool WriteBlobs(List<(string Hash, string Text)> blobs, out string error)
        {
            error = null;
            foreach ((string hash, string text) in blobs)
            {
                if (_blobsOnDisk.Contains(hash)) continue;
                string path = BlobPath(hash);
                if (!File.Exists(path) && !JsonFileStore.SaveText(path, text, JsonFileStore.NextSequence(), Health))
                { error = $"saved item {hash.Substring(0, 12)} could not be written"; return false; }
                _blobsOnDisk.Add(hash);
            }
            return true;
        }

        internal sealed class LoadResult
        {
            public readonly List<TreasurySnapshot> Vaults = new List<TreasurySnapshot>();
            public string MetaJson;
            public readonly List<string> Problems = new List<string>();
        }

        // A crash's journal is applied first: the vault files may hold only part of that commit.
        internal static LoadResult LoadLocked()
        {
            var r = new LoadResult();
            _written.Clear(); _metaHash = null; _blobsOnDisk.Clear(); _retry.Clear(); _retryMeta = false;
            _journalOpen = false; _savedTotal = 0; _savedByVault.Clear();
            _hashes = new ConditionalWeakTable<string, string>();
            _unresolved = new ConditionalWeakTable<string, object>();

            List<JournalEntry> unapplied = ReplayJournal(r);

            try { Directory.CreateDirectory(KmhDataPaths.TreasuryVaultDir); } catch { }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string[] files;
            try { files = Directory.GetFiles(KmhDataPaths.TreasuryVaultDir, "*.json"); }
            catch (Exception ex)
            {
                r.Problems.Add($"the vault folder could not be listed ({ex.Message})");
                JsonFileStore.NoteReadBlocked(KmhDataPaths.TreasuryVaultDir, ex.GetType().Name);
                files = Array.Empty<string>();
            }
            Array.Sort(files, StringComparer.Ordinal);
            var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in files) texts[Path.GetFileName(f)] = null;
            foreach (JournalEntry e in unapplied)
                if (e.Path != null && e.Path.StartsWith("Vaults/", StringComparison.Ordinal))
                    texts[e.Path.Substring("Vaults/".Length)] = e.Text ?? "\0deleted";

            foreach (KeyValuePair<string, string> kv in texts)
            {
                VaultFile vf;
                string path = Path.Combine(KmhDataPaths.TreasuryVaultDir, kv.Key);
                bool deleted = kv.Value == "\0deleted";
                if (kv.Value != null && !deleted)
                {
                    try { vf = JsonFileStore.FromJson<VaultFile>(kv.Value); }
                    catch (Exception ex) { r.Problems.Add($"{kv.Key} in the journal could not be read ({ex.Message})"); continue; }
                }
                else if (deleted && !File.Exists(path)) continue;
                else if (!JsonFileStore.TryLoad(path, out vf)) { r.Problems.Add($"{kv.Key} could not be read"); continue; }
                // A delete the journal still owes: the file stays known, so the next commit removes it.
                if (deleted)
                {
                    if (!string.IsNullOrEmpty(vf?.Vault?.OwnerKey)) { _written[vf.Vault.OwnerKey] = new Written { File = kv.Key, Hash = null }; _retry.Add(vf.Vault.OwnerKey); }
                    continue;
                }
                TreasurySnapshot v = vf?.Vault;
                if (v == null || string.IsNullOrEmpty(v.OwnerKey)) { r.Problems.Add($"{kv.Key} names no vault"); JsonFileStore.NoteStoreDamage(path, "it names no vault"); continue; }
                if (!seen.Add(v.OwnerKey)) { r.Problems.Add($"{kv.Key} repeats vault '{v.OwnerKey}'"); JsonFileStore.NoteStoreDamage(path, $"a second file claims vault '{v.OwnerKey}'"); continue; }
                ResolveBlobs(v, r);
                r.Vaults.Add(v);
                _written[v.OwnerKey] = new Written { File = kv.Key, Hash = kv.Value != null ? null : HashText(File.ReadAllText(path)) };
                long saved = SavedCharsOf(v);
                _savedByVault[v.OwnerKey] = saved;
                _savedTotal += saved;
            }

            foreach (JournalEntry e in unapplied)
                if (e.Path == MetaName) r.MetaJson = e.Text;
            if (r.MetaJson == null && File.Exists(KmhDataPaths.TreasuryMetaFile))
            {
                try { r.MetaJson = File.ReadAllText(KmhDataPaths.TreasuryMetaFile); _metaHash = HashText(r.MetaJson); }
                catch (Exception ex)
                {
                    r.Problems.Add($"{MetaName} could not be read ({ex.Message})");
                    JsonFileStore.NoteReadBlocked(KmhDataPaths.TreasuryMetaFile, ex.GetType().Name);
                }
            }
            if (unapplied.Count > 0)
            {
                _journalOpen = true;
                foreach (JournalEntry e in unapplied)
                    if (e.Path == MetaName) _retryMeta = true;
                foreach (TreasurySnapshot v in r.Vaults) if (_written.TryGetValue(v.OwnerKey, out Written w) && w.Hash == null) _retry.Add(v.OwnerKey);
            }
            return r;
        }

        private static List<JournalEntry> ReplayJournal(LoadResult r)
        {
            var left = new List<JournalEntry>();
            string path = KmhDataPaths.TreasuryJournalFile;
            if (!File.Exists(path)) return left;
            if (!JsonFileStore.TryLoad(path, out JournalFile j) || j?.Entries == null)
            {
                r.Problems.Add("the treasury journal could not be read");
                return left;
            }
            ServerLog.Warn($"Treasury: finishing a commit the last run left in the journal ({j.Entries.Count} file(s)).");
            foreach (JournalEntry e in j.Entries)
                if (!Apply(e, out string error)) { ServerLog.Error($"Treasury: journal replay - {error}"); left.Add(e); }
            if (left.Count == 0) JsonFileStore.DeleteDurable(path, Health);
            else left = j.Entries;
            return left;
        }

        // A missing or mismatched blob is damage: the item it saved cannot be rebuilt.
        private static void ResolveBlobs(TreasurySnapshot v, LoadResult r)
        {
            foreach (List<Items.KmhThingPayload> list in PayloadLists(v))
                foreach (Items.KmhThingPayload p in list)
                {
                    string token = p?.ScribeXml;
                    if (string.IsNullOrEmpty(token) || !token.StartsWith(BlobToken, StringComparison.Ordinal)) continue;
                    string hash = token.Substring(BlobToken.Length);
                    string path = hash.Length == 64 ? BlobPath(hash) : null;
                    string text = null;
                    try { if (path != null && File.Exists(path)) text = File.ReadAllText(path, Utf8); } catch { }
                    if (text != null && HashText(text) == hash)
                    {
                        p.ScribeXml = text;
                        _hashes.AddOrUpdate(text, hash);
                        _blobsOnDisk.Add(hash);
                        continue;
                    }
                    string why = text == null ? "is missing" : "does not match its name";
                    r.Problems.Add($"saved item {hash.Substring(0, Math.Min(12, hash.Length))} of vault '{v.OwnerKey}' {why}");
                    JsonFileStore.NoteStoreDamage(path ?? KmhDataPaths.TreasuryBlobDir + Path.DirectorySeparatorChar + "x", $"the saved item {hash} of vault '{v.OwnerKey}' {why}");
                    _unresolved.AddOrUpdate(token, Marker);
                }
        }

        internal static int CollectGarbageLocked(VaultTable vaults, DateTime olderThanUtc, int max)
        {
            var referenced = new HashSet<string>(StringComparer.Ordinal);
            foreach (TreasurySnapshot v in vaults.ReadOnlyValues)
                foreach (List<Items.KmhThingPayload> list in PayloadLists(v))
                    foreach (Items.KmhThingPayload p in list)
                    {
                        string blob = p?.ScribeXml;
                        if (string.IsNullOrEmpty(blob)) continue;
                        referenced.Add(_unresolved.TryGetValue(blob, out _) && blob.StartsWith(BlobToken, StringComparison.Ordinal)
                            ? blob.Substring(BlobToken.Length) : HashOf(blob));
                    }
            int deleted = 0;
            if (!Directory.Exists(KmhDataPaths.TreasuryBlobDir)) return 0;
            foreach (string f in Directory.EnumerateFiles(KmhDataPaths.TreasuryBlobDir, "*.xml", SearchOption.AllDirectories))
            {
                if (deleted >= max) break;
                string hash = Path.GetFileNameWithoutExtension(f);
                if (referenced.Contains(hash)) continue;
                try
                {
                    if (File.GetLastWriteTimeUtc(f) > olderThanUtc) continue;
                    File.Delete(f);
                    JsonFileStore.ForgetDeleted(f);
                    _blobsOnDisk.Remove(hash);
                    deleted++;
                }
                catch (Exception ex) { ServerLog.Verbose($"Treasury: could not remove unused saved item {hash.Substring(0, 12)} ({ex.Message})."); }
            }
            return deleted;
        }

        internal static bool StoreExists => File.Exists(KmhDataPaths.TreasuryMetaFile);

        // v1.3.1.1 reads only Treasury.json. With none it trades on an empty treasury; this one it cannot parse, so it
        // marks the treasury damaged and refuses every value move. The data-format stamp alone only makes it log.
        internal const string DowngradeGuardText =
            "\"Colony Nexus 1.4.0 keeps this treasury in Treasury/Vaults. Do not start an older Colony Nexus on this data: "
          + "write its Treasury.json from 1.4.0 first with 'kmh treasury-store export-legacy' (SETUP.txt, 'Going back to v1.3.1.1').\"";

        internal static bool IsDowngradeGuard(string path)
        {
            try
            {
                var f = new FileInfo(path);
                return f.Exists && f.Length < 4096 && File.ReadAllText(path).Trim() == DowngradeGuardText;
            }
            catch { return false; }
        }

        internal static void PlaceDowngradeGuard()
        {
            string path = KmhDataPaths.TreasuryFile, tmp = path + ".guard.tmp";
            if (File.Exists(path)) return;
            try
            {
                Directory.CreateDirectory(KmhDataPaths.TreasuryDir);
                File.WriteAllText(tmp, DowngradeGuardText);
                File.Move(tmp, path);
            }
            catch (Exception ex) { ServerLog.Warn($"Treasury: could not place the file that stops an older build trading on this data ({ex.Message}) - the next start tries again."); }
        }

        internal static void ForgetWrittenLocked()
        {
            _written.Clear(); _metaHash = null; _retry.Clear(); _retryMeta = false;
            _savedTotal = 0; _savedByVault.Clear();
        }

        internal static bool MatchesDisk(IEnumerable<TreasurySnapshot> live, out string why)
        {
            why = null;
            var byKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (TreasurySnapshot v in live) byKey[v.OwnerKey] = JsonFileStore.ToJson(Normalized(v));
            int n = 0;
            // No vault means no vault file, so the folder may never have been made.
            string[] files = Directory.Exists(KmhDataPaths.TreasuryVaultDir) ? Directory.GetFiles(KmhDataPaths.TreasuryVaultDir, "*.json") : Array.Empty<string>();
            foreach (string f in files)
            {
                VaultFile vf = JsonFileStore.FromJson<VaultFile>(File.ReadAllText(f));
                TreasurySnapshot v = vf?.Vault;
                if (v == null) { why = $"{Path.GetFileName(f)} holds no vault"; return false; }
                foreach (List<Items.KmhThingPayload> list in PayloadLists(v))
                    foreach (Items.KmhThingPayload p in list)
                        if (p?.ScribeXml != null && p.ScribeXml.StartsWith(BlobToken, StringComparison.Ordinal))
                        {
                            string hash = p.ScribeXml.Substring(BlobToken.Length);
                            string text = File.ReadAllText(BlobPath(hash), Utf8);
                            if (HashText(text) != hash) { why = $"saved item {hash.Substring(0, 12)} reads back wrong"; return false; }
                            p.ScribeXml = text;
                        }
                if (!byKey.TryGetValue(v.OwnerKey, out string expected)) { why = $"{Path.GetFileName(f)} holds vault '{v.OwnerKey}', which is not loaded"; return false; }
                if (JsonFileStore.ToJson(Normalized(v)) != expected) { why = $"vault '{v.OwnerKey}' reads back different"; return false; }
                n++;
            }
            if (n != byKey.Count) { why = $"{n} vault file(s) for {byKey.Count} vault(s)"; return false; }
            return true;
        }

        private static TreasurySnapshot Normalized(TreasurySnapshot v)
        {
            TreasurySnapshot c = KmhDeepCopy.Of(v);
            c.CanDeposit = false;
            c.CanWithdraw = false;
            return c;
        }
    }
}
