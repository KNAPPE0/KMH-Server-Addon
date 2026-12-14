using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KMHServerAddon.Diagnostics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Persistence
{
    // Append-only: a dispute record that can be edited in place is not evidence.
    internal static class TransactionLedger
    {
        private sealed class Entry
        {
            [JsonProperty("utc")]    public string Utc    { get; set; }
            [JsonProperty("seq")]    public long   Seq    { get; set; }
            [JsonProperty("vault")]  public string Vault  { get; set; }
            [JsonProperty("actor")]  public string Actor  { get; set; }
            [JsonProperty("kind")]   public string Kind   { get; set; }   // deposit / withdraw / house_credit / house_debit
            [JsonProperty("amount")] public long   Amount { get; set; }
            [JsonProperty("item")]   public string Item   { get; set; }   // "" for silver
            [JsonProperty("note")]   public string Note   { get; set; }
        }

        private static readonly ConcurrentQueue<Entry> _queue = new ConcurrentQueue<Entry>();
        private static readonly object _fileLock = new object();
        private static readonly JsonSerializerSettings _compact = new JsonSerializerSettings { Formatting = Formatting.None };
        private static long _seq;
        private static Task _flusher;
        private static CancellationTokenSource _cts;

        // at: when the change happened, for a line handed over only once its save succeeded.
        public static void Record(string vault, string actor, string kind, long amount, string item, string note, DateTime? at = null)
        {
            _queue.Enqueue(new Entry
            {
                Utc    = (at ?? DateTime.UtcNow).ToString("o"),
                Seq    = Interlocked.Increment(ref _seq),
                Vault  = vault  ?? "",
                Actor  = actor  ?? "",
                Kind   = kind   ?? "",
                Amount = amount,
                Item   = item   ?? "",
                Note   = note   ?? "",
            });
        }

        // House pool (not a treasury) - tax in / drain out.
        public static void RecordHousePool(bool credit, long amount, string note)
            => Record("_house", "", credit ? "house_credit" : "house_debit", amount, "", note);

        // For a line recorded after its change is already on disk: written now, never a flusher's beat behind it.
        public static void RecordSaved(string vault, string actor, string kind, long amount, string item, string note)
        {
            Record(vault, actor, kind, amount, item, note);
            Flush();
        }

        public static void RecordHousePoolSaved(bool credit, long amount, string note)
        {
            RecordHousePool(credit, amount, note);
            Flush();
        }

        public static void Start()
        {
            if (_flusher != null) return;
            _cts = new CancellationTokenSource();
            _flusher = Task.Run(() => RunLoop(_cts.Token));
            ServerLog.Verbose("TransactionLedger flusher started");
            PruneOld(KmhDataPaths.LedgerDir, DateTime.UtcNow);
            Maintenance.KmhScheduler.Register("ledger-prune", TimeSpan.FromHours(24),
                () => PruneOld(KmhDataPaths.LedgerDir, DateTime.UtcNow), Maintenance.KmhJobKind.Infrastructure, TimeSpan.FromHours(24));
        }

        // Dispute evidence only: open operations live in their stores, so a day file never holds one. Off until the owner
        // sets LedgerRetentionDays; never shorter than 'kmh history' keeps.
        internal const int KeepDays = 92;

        internal static int RetentionDays(int configured) => configured <= 0 ? 0 : Math.Max(KeepDays, configured);

        internal static int PruneOld(string dir, DateTime nowUtc)
            => PruneOld(dir, nowUtc, RetentionDays(Maintenance.MaintenanceConfig.Current.LedgerRetentionDays));

        internal static int PruneOld(string dir, DateTime nowUtc, int keepDays)
        {
            int n = 0;
            try
            {
                if (keepDays <= 0 || !Directory.Exists(dir)) return 0;
                string cutoff = nowUtc.AddDays(-keepDays).ToString("yyyyMMdd");
                foreach (string f in Directory.GetFiles(dir, "ledger-*.jsonl"))
                {
                    string day = DayOf(Path.GetFileName(f));
                    if (day == null || string.CompareOrdinal(day, cutoff) >= 0) continue;
                    lock (_fileLock) File.Delete(f);
                    n++;
                }
                if (n > 0) ServerLog.Verbose($"TransactionLedger: removed {n} day file(s) older than {keepDays} days.");
            }
            catch (Exception ex) { ServerLog.Warn($"TransactionLedger: pruning old days failed: {ex.Message}"); }
            return n;
        }

        // Only the flusher's own daily files; any other file in the folder is left alone.
        internal static string DayOf(string name)
        {
            const string pre = "ledger-", ext = ".jsonl";
            if (name == null || name.Length != pre.Length + 8 + ext.Length
                || !name.StartsWith(pre, StringComparison.Ordinal) || !name.EndsWith(ext, StringComparison.Ordinal)) return null;
            string d = name.Substring(pre.Length, 8);
            foreach (char c in d) if (c < '0' || c > '9') return null;
            return d;
        }

        // Stopped after the ordered shutdown flush, so its own final flush cannot append behind that snapshot.
        public static void Stop()
        {
            CancellationTokenSource cts = _cts;
            _cts = null; _flusher = null;
            try { cts?.Cancel(); } catch { /* already gone */ }
            Flush();
        }

        private static async Task RunLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
                catch (TaskCanceledException) { break; }
                Flush();
            }
            Flush();
        }

        // Held between queue and disk, so a failed write keeps the dispute evidence rather than losing it from both.
        private static readonly List<Entry> _pending = new List<Entry>();
        private static Func<string> _failAppendForTest;

        internal static int PendingCountForTest { get { lock (_fileLock) return _pending.Count; } }

        internal static IDisposable FailAppendForTest(Func<string> reason)
        {
            _failAppendForTest = reason;
            return new AppendFailureScope();
        }

        private sealed class AppendFailureScope : IDisposable
        {
            public void Dispose() => _failAppendForTest = null;
        }

        // Called by the flusher and the shutdown path at the same time, so it has to be safe concurrently.
        // False while anything is still held, so a force-save does not report the audit trail as written.
        public static bool Flush()
        {
            lock (_fileLock)
            {
                while (_queue.TryDequeue(out Entry e)) _pending.Add(e);
                if (_pending.Count == 0) return true;

                StringBuilder sb = new StringBuilder();
                foreach (Entry e in _pending) sb.AppendLine(JsonConvert.SerializeObject(e, _compact));
                try
                {
                    string injected = _failAppendForTest?.Invoke();
                    if (injected != null) throw new IOException(injected);
                    Directory.CreateDirectory(KmhDataPaths.LedgerDir);
                    File.AppendAllText(TodayFile(), sb.ToString());
                }
                catch (Exception ex)
                {
                    ServerLog.Warn($"TransactionLedger: could not write {_pending.Count} entr(y/ies), " +
                                   $"held for the next flush: {ex.Message}");
                    return false;
                }
                _pending.Clear();
                return true;
            }
        }

        private static string TodayFile()
            => Path.Combine(KmhDataPaths.LedgerDir, $"ledger-{DateTime.UtcNow:yyyyMMdd}.jsonl");

        // Flushes first, or a transaction still queued reads as though it never happened.
        public static List<string> ReadRecent(int count, string userFilter = null)
        {
            Flush();
            List<string> outLines = new List<string>();
            string filt = string.IsNullOrWhiteSpace(userFilter) ? null : userFilter.Trim();
            try
            {
                if (!Directory.Exists(KmhDataPaths.LedgerDir)) return outLines;
                string[] files = Directory.GetFiles(KmhDataPaths.LedgerDir, "ledger-*.jsonl")
                    .OrderByDescending(Path.GetFileName, StringComparer.Ordinal).ToArray();
                foreach (string f in files)
                {
                    string[] lines;
                    try { lines = File.ReadAllLines(f); } catch { continue; }
                    for (int i = lines.Length - 1; i >= 0 && outLines.Count < count; i--)
                    {
                        string formatted = Format(lines[i], filt);
                        if (formatted != null) outLines.Add(formatted);
                    }
                    if (outLines.Count >= count) break;
                }
            }
            catch (Exception ex) { ServerLog.Warn($"TransactionLedger read failed: {ex.Message}"); }
            return outLines;
        }

        // One pass for 'snapshot all': each user gets the lines ReadRecent(count, user) would, without one full read per player.
        public static Dictionary<string, List<string>> ReadRecentByUser(int count)
        {
            Flush();
            var byUser = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            void Add(string user, string line)
            {
                if (string.IsNullOrWhiteSpace(user)) return;
                if (!byUser.TryGetValue(user.Trim(), out List<string> l)) byUser[user.Trim()] = l = new List<string>();
                if (l.Count < count) l.Add(line);
            }
            try
            {
                if (!Directory.Exists(KmhDataPaths.LedgerDir)) return byUser;
                string[] files = Directory.GetFiles(KmhDataPaths.LedgerDir, "ledger-*.jsonl")
                    .OrderByDescending(Path.GetFileName, StringComparer.Ordinal).ToArray();
                foreach (string f in files)
                {
                    string[] lines;
                    try { lines = File.ReadAllLines(f); } catch { continue; }
                    for (int i = lines.Length - 1; i >= 0; i--)
                    {
                        string formatted = Describe(lines[i], out string vaultUser, out string actor);
                        if (formatted == null) continue;
                        Add(vaultUser, formatted);
                        if (!actor.Trim().Equals(vaultUser.Trim(), StringComparison.OrdinalIgnoreCase)) Add(actor, formatted);
                    }
                }
            }
            catch (Exception ex) { ServerLog.Warn($"TransactionLedger read failed: {ex.Message}"); }
            return byUser;
        }

        private static string Format(string json, string userFilter)
        {
            string line = Describe(json, out string vaultUser, out string actor);
            if (line == null || userFilter == null) return line;
            return vaultUser.Equals(userFilter, StringComparison.OrdinalIgnoreCase) || actor.Equals(userFilter, StringComparison.OrdinalIgnoreCase) ? line : null;
        }

        private static string Describe(string json, out string vaultUser, out string actor)
        {
            vaultUser = ""; actor = "";
            try
            {
                JObject o = JObject.Parse(json);
                string vault = (string)o["vault"] ?? "";
                actor = (string)o["actor"] ?? "";
                vaultUser = vault.StartsWith("_personal:", StringComparison.OrdinalIgnoreCase) ? vault.Substring("_personal:".Length) : vault;
                string utc  = (string)o["utc"] ?? "";
                string kind = (string)o["kind"] ?? "";
                long   amt  = (long?)o["amount"] ?? 0;
                string item = (string)o["item"] ?? "";
                string note = (string)o["note"] ?? "";
                string what = string.IsNullOrEmpty(item) ? $"{amt} silver" : $"{amt}x {item}";
                return $"{utc}  {vault}  {kind} {what}  ({note})";
            }
            catch { return null; }
        }
    }
}
