using System.Collections.Generic;

namespace KMHServerAddon.Transactions
{
    // A non-terminal transaction is never dropped: boot reconciliation is the only thing that can resolve it.
    internal static class KmhTxPrune
    {
        // A terminal row with an unconfirmed delivery is not finished: dropping it orphans the delivery from what owes it.
        public static bool IsFinished(KmhTransaction t)
            => t != null && KmhTxStateMachine.IsTerminal(t.State) && !HasOutstandingDelivery(t);

        public static bool HasOutstandingDelivery(KmhTransaction t)
            => t != null && !string.IsNullOrEmpty(t.DeliveryId)
            && Features.Delivery.DeliveryStore.IsOwed(t.DeliveryId);

        // The oldest finished rows past the cap, by insertion order, so a caller can carry anything that must outlive them.
        public static List<KmhTransaction> SelectForPrune(List<KmhTransaction> records, int maxTerminal)
            => Util.KmhRetention.Oldest(records, IsFinished, maxTerminal);

        // Exactly the selected rows: re-deciding could drop one whose ack landed since, with its request key not carried.
        public static int Remove(List<KmhTransaction> records, List<KmhTransaction> doomed)
            => Util.KmhRetention.Remove(records, doomed);
    }
}
