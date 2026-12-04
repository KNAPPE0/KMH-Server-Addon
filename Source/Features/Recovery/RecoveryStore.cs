using System;
using System.Collections.Generic;
using KMHServerAddon.Features.Recovery.Dto;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Features.Recovery
{
    internal static class RecoveryStore
    {
        private static readonly object _lock = new object();
        private static readonly List<RecoveryRecord> _records = new List<RecoveryRecord>();
        private static long _nextId = 1;

        private const int MaxResolvedRetained = 200;

        private sealed class PersistedState
        {
            public long NextId { get; set; } = 1;
            public List<RecoveryRecord> Records { get; set; } = new List<RecoveryRecord>();
        }

        public static int HeldCount { get { lock (_lock) { int n = 0; foreach (RecoveryRecord r in _records) if (IsHeld(r)) n++; return n; } } }

        private static bool IsHeld(RecoveryRecord r) => RecoveryPrune.IsHeld(r);

        public static void LoadFromDisk()
        {
            if (!JsonFileStore.TryLoad(KmhDataPaths.RecoveryFile, out PersistedState s) || s == null) return;
            lock (_lock)
            {
                _records.Clear();
                if (s.Records != null) _records.AddRange(s.Records);
                _nextId = Math.Max(1, s.NextId);
                foreach (RecoveryRecord r in _records) if (r != null && r.Id >= _nextId) _nextId = r.Id + 1;
                RecoveryPrune.PruneResolved(_records, MaxResolvedRetained);   // shrink a legacy file that predates the cap
            }
            int held = HeldCount;
            if (held > 0) Diagnostics.ServerLog.Warn($"Recovery: loaded {held} held item/silver record(s) awaiting admin triage ('kmh recover list').");

            // Deliberately NOT re-held: only a human can settle whether it arrived; re-delivering could duplicate value.
            List<RecoveryRecord> interrupted = new List<RecoveryRecord>();
            lock (_lock)
                foreach (RecoveryRecord r in _records)
                    if (RecoveryPrune.IsDelivering(r)) interrupted.Add(r);
            foreach (RecoveryRecord r in interrupted)
                Diagnostics.ServerLog.Error($"Recovery #{r.Id}: INTERRUPTED mid-delivery - {Describe(r)}. It may or may " +
                    "not have reached them. Check with the player, then 'kmh recover drop' it or leave it resolved.");
        }

        // False means in-memory only; a triage the disk never took hands the same held value out again after a restart.
        public static bool SaveToDisk()
        {
            PersistedState s = new PersistedState();
            long seq;
            lock (_lock) { s.NextId = _nextId; s.Records = KmhDeepCopy.OfList(_records); seq = JsonFileStore.NextSequence(); }
            bool ok = JsonFileStore.Save(KmhDataPaths.RecoveryFile, s, seq);
            // Only what this snapshot held is on disk now; a hold added after it is still memory-only.
            if (ok) lock (_lock) foreach (RecoveryRecord r in s.Records) _memoryOnly.Remove(r.Id);
            return ok;
        }

        // Parked value is season-scoped economy state, so it clears with everything else.
        public static void ClearForNewSeason() { lock (_lock) { _records.Clear(); _nextId = 1; } SaveToDisk(); }

        // A reset keeps sale tax filed under the user: it is the house pool's or a guild's, not theirs to lose.
        public static int ClearUser(string user, bool keepSaleTax = false)
        {
            if (string.IsNullOrEmpty(user)) return 0;
            int n;
            lock (_lock) n = _records.RemoveAll(r => r != null && string.Equals(r.User, user, StringComparison.OrdinalIgnoreCase)
                                                    && !(keepSaleTax && IsSaleTax(r)));
            if (n > 0) SaveToDisk();
            return n;
        }

        public static long HoldItem(string user, Items.KmhThingPayload payload, string source, string reason)
        {
            if (payload == null) return 0;
            RecoveryRecord r = NewRecord(user, source, reason);
            r.Kind = "item"; r.Payload = payload;
            Commit(r, $"item held: {Items.KmhItemSafety.DescribeStateForLedger(payload)} for '{user}' ({source}: {reason})");
            return r.Id;
        }

        public static int HeldCountFor(string user)
        {
            if (string.IsNullOrEmpty(user)) return 0;
            int n = 0;
            lock (_lock)
                foreach (RecoveryRecord r in _records)
                    if (RecoveryPrune.IsHeld(r) && string.Equals(r.User, user, StringComparison.OrdinalIgnoreCase)) n++;
            return n;
        }

        public static long HoldSilver(string user, long amount, string source, string reason)
        {
            if (amount <= 0) return 0;
            RecoveryRecord r = NewRecord(user, source, reason);
            r.Kind = "silver"; r.Silver = amount;
            Commit(r, $"{amount} silver held for '{user}' ({source}: {reason})");
            return r.Id;
        }

        internal const string GuildTaxReason = "guild sale tax could not be credited";
        internal const string HouseTaxReason = "house tax could not be credited";

        // The buyer paid it as tax, so it is the house pool's whoever it is held under (owner decision T-D11).
        internal static bool IsHouseTax(RecoveryRecord r) => r != null && r.Kind == "silver" && r.Reason == HouseTaxReason;

        // Owed to the house pool or a guild, not to the seller it is filed under.
        internal static bool IsSaleTax(RecoveryRecord r) => IsHouseTax(r) || (r != null && r.Kind == "silver" && r.Reason == GuildTaxReason);

        // With the hold's time: a new season numbers records from 1 again, and an old marker must not read as paid.
        private static string RetryMarker(RecoveryRecord r) => $"recovery:{r.Id}:{r.UtcTicks}";

        // Held under the seller: keyed on the guild's name, a retry would pay a personal vault of that name.
        public static long HoldGuildTax(string seller, string guild, long amount, string source, string identity = null)
        {
            if (amount <= 0) return 0;
            if (string.IsNullOrEmpty(guild)) return HoldSilver(seller, amount, source, "guild sale tax with no guild could not be credited");
            RecoveryRecord r = NewRecord(seller, source, GuildTaxReason);
            r.Kind = "silver"; r.Silver = amount; r.Guild = guild; r.GuildIdentity = identity;
            Commit(r, $"{amount} silver of guild sale tax held for guild '{guild}' (seller '{seller}', {source})");
            return r.Id;
        }

        // The leg's settlement key rides the source, so a sale replayed after a crash finds its tax whatever the note says.
        private static string SaleTaxTag(string key) => $"[{key}]";

        // Held or already resolved: either way Recovery owns that leg, and crediting it as well would pay it twice.
        public static bool HoldsSaleTax(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            lock (_lock) return FindSaleTaxLocked(SaleTaxTag(key)) != null;
        }

        private static RecoveryRecord FindSaleTaxLocked(string tag)
        {
            foreach (RecoveryRecord r in _records)
                if (r != null && r.Kind == "silver" && r.Source != null && r.Source.EndsWith(tag, StringComparison.Ordinal)) return r;
            return null;
        }

        // Once per settlement leg: a guild leg names its guild, a house leg (guild null) is the house pool's.
        public static long HoldSaleTaxOnce(string seller, long amount, string note, string key, string guild = null, string identity = null)
        {
            if (amount <= 0) return 0;
            if (string.IsNullOrEmpty(key) || (guild != null && guild.Length == 0))
                return guild == null ? HoldSilver(seller, amount, note, HouseTaxReason) : HoldGuildTax(seller, guild, amount, note, identity);
            RecoveryRecord held;
            lock (_lock)
            {
                RecoveryRecord found = FindSaleTaxLocked(SaleTaxTag(key));
                if (found != null) return found.Id;
                held = NewRecord(seller, $"{note} {SaleTaxTag(key)}", guild == null ? HouseTaxReason : GuildTaxReason);
                held.Kind = "silver"; held.Silver = amount;
                if (guild != null) { held.Guild = guild; held.GuildIdentity = identity; }
            }
            Commit(held, guild == null ? $"{amount} silver of house tax held for the house pool (seller '{seller}', {held.Source})"
                                       : $"{amount} silver of guild sale tax held for guild '{guild}' (seller '{seller}', {held.Source})");
            return held.Id;
        }

        // Older builds held it with the guild's name as User.
        internal static bool IsLegacyGuildTax(RecoveryRecord r)
            => r != null && r.Kind == "silver" && string.IsNullOrEmpty(r.Guild) && r.Reason == GuildTaxReason;

        // Keyed on source: a settlement replayed after a crash finds its hold (held or already resolved) and adds none.
        public static long HoldSilverOnce(string user, long amount, string source, string reason)
        {
            if (amount <= 0 || string.IsNullOrEmpty(source)) return 0;
            RecoveryRecord held;
            // Looked up and added in one section, so two settlements of one source at once hold it once.
            lock (_lock)
            {
                foreach (RecoveryRecord r in _records)
                    if (r.Kind == "silver" && string.Equals(r.Source, source, StringComparison.Ordinal)) return r.Id;
                held = NewRecord(user, source, reason);
                held.Kind = "silver"; held.Silver = amount;
            }
            Commit(held, $"{amount} silver held for '{user}' ({source}: {reason})");
            return held.Id;
        }

        // Keyed on source like HoldSilverOnce: a step re-run after a crash finds its hold instead of adding a second.
        public static long HoldItemOnce(string user, Items.KmhThingPayload payload, string source, string reason)
        {
            if (payload == null || string.IsNullOrEmpty(source)) return 0;
            RecoveryRecord held;
            lock (_lock)
            {
                foreach (RecoveryRecord r in _records)
                    if (r.Kind == "item" && string.Equals(r.Source, source, StringComparison.Ordinal)) return r.Id;
                held = NewRecord(user, source, reason);
                held.Kind = "item"; held.Payload = payload;
            }
            // The caller takes the value only against a hold on disk, so one the disk refused is withdrawn, not kept in memory.
            if (!SaveToDisk())
            {
                lock (_lock) _records.Remove(held);
                Diagnostics.ServerLog.Warn($"Recovery: could not write the hold for {source} - nothing was taken.");
                return 0;
            }
            Diagnostics.ServerLog.Warn($"Recovery #{held.Id}: item held: {Items.KmhItemSafety.DescribeStateForLedger(payload)} for '{user}' "
                                     + $"({source}: {reason}). Triage with 'kmh recover retry|refund|drop {held.Id}'.");
            return held.Id;
        }

        private static RecoveryRecord NewRecord(string user, string source, string reason)
        {
            RecoveryRecord r = new RecoveryRecord { User = user ?? "", Source = source ?? "", Reason = reason ?? "", UtcTicks = DateTime.UtcNow.Ticks };
            lock (_lock) { r.Id = _nextId++; _records.Add(r); }
            return r;
        }

        // Holds whose write failed, so they are not reported as durable; cleared by any later successful save.
        private static readonly HashSet<long> _memoryOnly = new HashSet<long>();

        public static int MemoryOnlyHoldCount { get { lock (_lock) return _memoryOnly.Count; } }

        // Recovery is the last net under every other store, so a memory-only hold must never be reported as safe.
        private static void Commit(RecoveryRecord r, string logLine)
        {
            if (!SaveToDisk())
            {
                lock (_lock) _memoryOnly.Add(r.Id);
                Diagnostics.ServerLog.Error(
                    $"Recovery #{r.Id}: {logLine}. THE HOLD IS NOT ON DISK - KMH-Data could not be written, so this " +
                    $"value exists only in memory and is lost if the server stops before the retry succeeds. It is " +
                    $"re-saved every minute until KMH-Data is writable; fix free space and permissions now.");
                return;
            }
            // An ownerless record can never resolve itself - retry and refund both target the owner.
            if (string.IsNullOrEmpty(r.User))
            {
                Diagnostics.ServerLog.Error(
                    $"Recovery #{r.Id}: {logLine}. NO OWNER RECORDED - the value is safe but 'retry'/'refund' cannot " +
                    $"succeed. Reassign it with 'kmh recover drop {r.Id} <player>'. A blank owner means the source " +
                    $"row was malformed - check that store for corruption.");
                return;
            }
            Diagnostics.ServerLog.Warn($"Recovery #{r.Id}: {logLine}. Triage with 'kmh recover retry|refund|drop {r.Id}'.");
        }

        public static List<RecoveryRecord> Snapshot(bool includeResolved)
        {
            lock (_lock)
            {
                List<RecoveryRecord> outl = new List<RecoveryRecord>();
                foreach (RecoveryRecord r in _records) if (includeResolved || IsHeld(r)) outl.Add(r);
                return outl;
            }
        }

        public static List<RecoveryRecord> ForUser(string user)
        {
            List<RecoveryRecord> outl = new List<RecoveryRecord>();
            if (string.IsNullOrEmpty(user)) return outl;
            lock (_lock)
                foreach (RecoveryRecord r in _records)
                    if (IsHeld(r) && string.Equals(r.User, user, StringComparison.OrdinalIgnoreCase)) outl.Add(r);
            return outl;
        }

        // Silver and units still held for a player, apart: the conservation tests add them to what the stores hold.
        internal static (long Silver, int Items) HeldTotalsForTest(string user)
        {
            long s = 0; int i = 0;
            foreach (RecoveryRecord rec in ForUser(user))
            {
                if (rec == null || rec.Status == "resolved") continue;
                if (rec.Kind == "silver") s += rec.Silver;
                else if (rec.Payload != null) i += rec.Payload.StackCount;
            }
            return (s, i);
        }

        public static bool Retry(long id, out string message)
        {
            RecoveryRecord r = ClaimHeld(id);   // claimed atomically, or two concurrent triage calls both deliver it
            if (r == null) { message = $"no held record #{id}"; return false; }
            if (string.IsNullOrEmpty(r.User)) { Unclaim(r); message = $"#{id} has no owner - use 'kmh recover drop {id} <player>'"; return false; }
            if (IsLegacyGuildTax(r)) { Unclaim(r); message = LegacyGuildTaxRefusal(r); return false; }
            bool pool = IsHouseTax(r);
            bool ok = pool ? Features.Marketplace.MarketplaceStore.TryCreditHousePoolOnce(RetryMarker(r), r.Silver, $"recovery #{r.Id} house tax")
                : string.IsNullOrEmpty(r.Guild) ? Deliver(r, r.User)
                : Features.Treasury.TreasuryStore.SettleGuildTaxOnce(r.Guild, string.IsNullOrEmpty(r.GuildIdentity) ? null : r.GuildIdentity,
                                                                     RetryMarker(r), r.Silver, r.User, $"recovery #{r.Id} guild sale tax");
            string to = pool ? "the house pool" : string.IsNullOrEmpty(r.Guild) ? r.User : $"guild '{r.Guild}' (or {r.User} if it is gone)";
            if (ok) { Resolve(r, "retried to " + (pool ? "the house pool" : string.IsNullOrEmpty(r.Guild) ? r.User : "guild " + r.Guild)); message = $"#{id} delivered to {to}"; }
            // Names where it was going: a house or guild tax named after the seller reads as theirs to drop to.
            else    { Unclaim(r); message = $"#{id} could not be paid to {to} - it stays held"; }
            return ok;
        }

        public static bool RefundAsSilver(long id, out string message)
        {
            RecoveryRecord r = ClaimHeld(id);
            if (r == null) { message = $"no held record #{id}"; return false; }
            if (string.IsNullOrEmpty(r.User)) { Unclaim(r); message = $"#{id} has no owner - use 'kmh recover drop {id} <player>'"; return false; }
            if (IsLegacyGuildTax(r)) { Unclaim(r); message = LegacyGuildTaxRefusal(r); return false; }
            if (IsHouseTax(r)) { Unclaim(r); message = $"#{id} is house tax the buyer paid - it belongs to the house pool; use 'kmh recover retry {id}'"; return false; }
            string why = "";
            long silver = r.Kind == "silver" ? r.Silver : PayloadSilver(r.Payload, out why);
            if (silver <= 0)
            {
                Unclaim(r);
                message = $"#{id} cannot be refunded as silver: " + (why.Length > 0 ? why : "no resolvable value; use retry or drop");
                return false;
            }
            if (!Features.Treasury.TreasuryStore.DepositSilver(r.User, (int)Math.Min(int.MaxValue, silver), $"recovery #{id} refund"))
            { Unclaim(r); message = $"#{id} refund to {r.User} failed (target invalid) - it stays held"; return false; }
            Resolve(r, $"refunded {silver} silver to {r.User}");
            message = $"#{id} refunded {silver} silver to {r.User}";
            return true;
        }

        public static bool DropToPlayer(long id, string player, out string message)
        {
            if (string.IsNullOrEmpty(player)) { message = "specify a player"; return false; }
            RecoveryRecord r = ClaimHeld(id);
            if (r == null) { message = $"no held record #{id}"; return false; }
            bool ok = Deliver(r, player);
            if (ok) { Resolve(r, $"dropped to {player}"); message = $"#{id} delivered to {player}"; }
            else    { Unclaim(r); message = $"#{id} could not be delivered to {player}"; }
            return ok;
        }

        // The claim reaches disk BEFORE the value moves: an in-memory mark stops concurrent triage but not a restart.
        private static RecoveryRecord ClaimHeld(long id)
        {
            lock (_lock)
                foreach (RecoveryRecord r in _records)
                    if (r.Id == id)
                    {
                        RecoveryRecord claimed = TryClaimRecord(r);
                        if (claimed == null) return null;
                        if (SaveToDisk()) return claimed;
                        r.Status = RecoveryPrune.StatusHeld;
                        Diagnostics.ServerLog.Warn($"Recovery #{id}: could not record the claim - it stays held and nothing was delivered.");
                        return null;
                    }
            return null;
        }

        // Not atomic on its own - the safety comes from ClaimHeld holding _lock around this call.
        internal static RecoveryRecord TryClaimRecord(RecoveryRecord r)
        {
            if (r == null || !IsHeld(r)) return null;
            r.Status = RecoveryPrune.StatusDelivering;
            return r;
        }

        private static void Unclaim(RecoveryRecord r)
        {
            lock (_lock) { if (r != null) r.Status = RecoveryPrune.StatusHeld; }
            // Put back on disk too, or the record stays "delivering" there and reads as interrupted at the next boot.
            SaveToDisk();
        }

        private static string LegacyGuildTaxRefusal(RecoveryRecord r)
            => $"#{r.Id} is guild sale tax an older build held under the guild's name '{r.User}', which would pay a personal vault of "
             + $"that name - use 'kmh recover drop {r.Id} <player>' to pay the guild's owner or the seller.";

        // Does not resolve the record - the caller decides that once delivery has actually succeeded.
        private static bool Deliver(RecoveryRecord r, string target)
        {
            if (r.Kind == "silver") return Features.Treasury.TreasuryStore.DepositSilver(target, (int)Math.Min(int.MaxValue, r.Silver), $"recovery #{r.Id}");
            return r.Payload != null && Features.Treasury.TreasuryStore.DepositPayload(target, r.Payload, $"recovery #{r.Id}");
        }

        private static void Resolve(RecoveryRecord r, string how)
        {
            lock (_lock)
            {
                r.Status = RecoveryPrune.StatusResolved; r.Resolution = $"{how} @ {DateTime.UtcNow:yyyy-MM-dd HH:mm}Z";
                RecoveryPrune.PruneResolved(_records, MaxResolvedRetained);
            }
            // Already delivered: an unwritten resolution leaves "delivering" on disk for boot triage - neither a silent double nor a loss.
            if (!SaveToDisk())
                Diagnostics.ServerLog.Error($"Recovery #{r.Id}: DELIVERED but the resolution could not be saved. " +
                    "It will be listed as interrupted at the next boot - confirm with the player before re-issuing it.");
        }

        // Owner-pinned value or nothing: payload MarketValue and the catalog's first-seen figure both rode in from a client.
        private static long PayloadSilver(Items.KmhThingPayload p, out string refusal)
        {
            refusal = "";
            if (p == null || string.IsNullOrEmpty(p.DefName)) { refusal = "the record names no item"; return 0; }

            (long value, bool pinned) = Features.ItemLabels.ItemLabelCache.ValueInfo(p.DefName);
            if (!pinned || value <= 0)
            {
                refusal = $"'{p.DefName}' has no server-owned value" +
                          (value > 0 ? " (the catalog figure came from a client)" : "") +
                          $" - set one with 'kmh catalog {p.DefName} <silver>', or use retry/drop";
                return 0;
            }
            return value * Math.Max(1, p.StackCount);
        }

        public static string Describe(RecoveryRecord r)
        {
            if (r == null) return "?";
            string what = r.Kind == "silver" ? $"{r.Silver} silver" : Items.KmhItemSafety.DescribeStateForLedger(r.Payload);
            string age = new DateTime(r.UtcTicks, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm") + "Z";
            string owner = IsHouseTax(r) ? $"house pool (sale by {r.User})" : string.IsNullOrEmpty(r.User) ? "(orphaned)" : r.User;
            string state = IsHeld(r) ? "HELD" : "resolved";
            return $"#{r.Id} [{state}] {what} -> {owner}  ({r.Source}; {r.Reason}; {age})" + (IsHeld(r) ? "" : $"  [{r.Resolution}]");
        }
    }
}
