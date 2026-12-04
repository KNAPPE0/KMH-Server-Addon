using System;
using System.Collections.Generic;
using KMHServerAddon.Features.Recovery.Dto;

namespace KMHServerAddon.Features.Recovery
{
    // Held records are never dropped: they still hold real value awaiting triage.
    internal static class RecoveryPrune
    {
        public const string StatusHeld       = "held";
        public const string StatusDelivering = "delivering";
        public const string StatusResolved   = "resolved";

        public static bool IsHeld(RecoveryRecord r)
            => r != null && string.Equals(r.Status, StatusHeld, StringComparison.OrdinalIgnoreCase);

        // Written before the value moves and cleared after, so at boot it means interrupted: not re-deliverable, not forgettable.
        public static bool IsDelivering(RecoveryRecord r)
            => r != null && string.Equals(r.Status, StatusDelivering, StringComparison.OrdinalIgnoreCase);

        // Drops from the front, so "keep the newest" holds only while the list stays in oldest-first order.
        public static int PruneResolved(List<RecoveryRecord> records, int maxResolved)
            => Util.KmhRetention.Remove(records, Util.KmhRetention.Oldest(records, IsPrunable, maxResolved));

        // Only finished records: a delivering one is the sole evidence that value may or may not have arrived.
        private static bool IsPrunable(RecoveryRecord r) => r != null && !IsHeld(r) && !IsDelivering(r);
    }
}
