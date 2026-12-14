using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Features.Guilds.Contributions
{
    // Append-only storage; every derived meaning lives in KmhContributions.Derive rather than here.
    internal static class KmhGuildContributionLedger
    {
        private sealed class State { public List<KmhGuildContribution> Records { get; set; } = new List<KmhGuildContribution>(); }

        private static readonly object _lock = new object();
        private static State _state = new State();

        // Every append rewrites the file, so history is bounded; a clawback looks back one season at most.
        internal static readonly TimeSpan KeepFor = TimeSpan.FromDays(180);

        public static void LoadFromDisk()
        {
            int dropped;
            lock (_lock)
            {
                _state = JsonFileStore.TryLoad(KmhDataPaths.GuildContributionsFile, out State s) && s?.Records != null
                    ? s : new State();
                dropped = PruneLocked(DateTime.UtcNow.Ticks - KeepFor.Ticks);
            }
            if (dropped > 0) ServerLog.Info($"Guild contributions: dropped {dropped} record(s) older than {KeepFor.TotalDays:0} days.");
        }

        // An undated record is kept: losing a donation would shrink a clawback no one can explain.
        private static int PruneLocked(long cutoffTicks)
            => _state.Records.RemoveAll(c => c == null || (TicksOf(c) > 0 && TicksOf(c) < cutoffTicks));

        // The reset empties every vault, so last season's donations no longer stand for anything to take back.
        public static void ClearForNewSeason()
        {
            long seq;
            lock (_lock) { _state = new State(); seq = JsonFileStore.NextSequence(); }
            Save(new State(), seq);
        }

        // A copy taken under the lock is serialized outside it, so an append racing the write cannot tear it.
        private static bool Save(State s, long seq)
        {
            try { return JsonFileStore.SaveCompact(KmhDataPaths.GuildContributionsFile, s, seq); }
            catch (Exception ex) { ServerLog.Warn($"Guild contributions: save failed ({ex.Message})."); return false; }
        }

        // Boot materializes the file so the next integrity scan reads an empty ledger instead of reporting it missing.
        public static bool SaveToDisk()
        {
            State s;
            long  seq;
            lock (_lock) { s = KmhDeepCopy.Of(_state); seq = JsonFileStore.NextSequence(); }
            return Save(s, seq);
        }

        // Members contribute only by donating silver; the Item type stays readable for the file format, nothing writes it.
        public static void RecordSilver(string guild, string player, long amount, string txId = "")
            => Record(guild, player, KmhContributionType.Silver, amount, txId, "");

        public static void RecordReturn(string guild, string player, long amount, string txId, string reason)
            => Record(guild, player, KmhContributionType.Return, amount, txId, reason);

        // Undoes a recorded withdrawal whose silver came back to the vault.
        public static void RecordRecredit(string guild, string player, long amount, string txId, string reason)
            => Record(guild, player, KmhContributionType.Adjustment, amount, txId, reason);

        private static void Record(string guild, string player, KmhContributionType type, long silver, string txId, string reason)
        {
            if (string.IsNullOrEmpty(guild) || string.IsNullOrEmpty(player) || silver <= 0) return;
            Append(new KmhGuildContribution
            {
                Id = Guid.NewGuid().ToString("N"), GuildId = guild, PlayerId = player, TransactionId = txId ?? "",
                Type = type, SilverValue = silver, Reason = reason ?? "", TimestampUtc = DateTime.UtcNow.ToString("o"),
            });
        }

        // Records never change once added, so a shallow copy of the list is a safe snapshot.
        private static void Append(KmhGuildContribution c)
        {
            State s;
            long  seq;
            lock (_lock) { _state.Records.Add(c); s = new State { Records = new List<KmhGuildContribution>(_state.Records) }; seq = JsonFileStore.NextSequence(); }
            AppendedForTest?.Invoke();
            Save(s, seq);
        }

        internal static Action AppendedForTest;

        internal static void RecordAtForTest(string guild, string player, long silver, DateTime utc)
            => Append(new KmhGuildContribution
            {
                Id = Guid.NewGuid().ToString("N"), GuildId = guild, PlayerId = player, Type = KmhContributionType.Silver,
                SilverValue = silver, TimestampUtc = utc.ToString("o"),
            });

        public static List<KmhGuildContribution> ForPlayer(string guild, string player)
        {
            var outp = new List<KmhGuildContribution>();
            lock (_lock)
                foreach (KmhGuildContribution c in _state.Records)
                    if (c != null && Util.KmhSafe.Eq(c.GuildId, guild) && Util.KmhSafe.Eq(c.PlayerId, player)) outp.Add(c);
            return outp;
        }

        public static KmhContributionSummary SummaryFor(string guild, string player)
            => KmhContributions.Derive(ForPlayer(guild, player));

        // Records from sinceUtcTicks on, so a guild re-created under an old name never answers for the old one's donations.
        public static KmhContributionSummary SummaryFor(string guild, string player, long sinceUtcTicks)
            => KmhContributions.Derive(ForPlayer(guild, player).FindAll(c => sinceUtcTicks <= 0 || TicksOf(c) >= sinceUtcTicks));

        private static long TicksOf(KmhGuildContribution c)
            => DateTime.TryParse(c.TimestampUtc, System.Globalization.CultureInfo.InvariantCulture,
                                 System.Globalization.DateTimeStyles.RoundtripKind, out DateTime t) ? t.ToUniversalTime().Ticks : 0;

        public static List<string> GuildsOf(string player) => Distinct(c => Util.KmhSafe.Eq(c.PlayerId, player) ? c.GuildId : null);

        public static List<string> PlayersIn(string guild) => Distinct(c => Util.KmhSafe.Eq(c.GuildId, guild) ? c.PlayerId : null);

        private static List<string> Distinct(Func<KmhGuildContribution, string> pick)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            lock (_lock)
                foreach (KmhGuildContribution c in _state.Records)
                    if (c != null && pick(c) is string v && v.Length > 0) seen.Add(v);
            return new List<string>(seen);
        }
    }
}
