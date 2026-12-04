using System;
using System.Collections.Generic;
using System.Linq;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Maintenance
{
    // A store missing from the player snapshot understates what that player holds.
    internal static class KmhSnapshotCoverageSelfTest
    {
        // Value-bearing keys are marked so a future edit sees the stakes.
        private static readonly string[] RequiredKeys =
        {
            "standings", "colonist", "roster", "reputation",
            "treasury",             // value
            "guild", "guild_invites",
            "marketplace_listings", // value (escrowed listings)
            "auctions",             // value (escrowed bids/items)
            "wants",                // value (escrowed silver)
            "quests",               // value (escrowed bounty)
            "sites",
            "roadworks",            // value (reserved project escrow)
            "notifications",
            "player_mail",          // value (escrowed attachments, both directions)
            "recovery",             // value (parked undeliverable goods)
            "blocks", "linked_account", "guild_contributions", "ledger",
        };

        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var results = new List<(string, bool, string)>();

            // A username that cannot exist, or the smoketest leaves a permanent empty row behind.
            const string probe = ProbeUser;
            List<string> included;
            try { included = KmhSnapshot.PlayerStoreKeys(probe); }
            catch (Exception ex)
            {
                results.Add(("Snapshot: player gather runs", false, ex.GetType().Name + ": " + ex.Message));
                Cleanup(probe);
                return results;
            }

            // Captured before the cleanup, or it proves the cleanup works rather than that the gather is clean.
            bool gatherCreatedAVault = Features.Treasury.TreasuryStore.HasVaultForUser(probe);
            Cleanup(probe);

            results.Add(("Snapshot: player gather runs", included != null, $"{included?.Count ?? 0} store(s) gathered"));
            results.Add(("Snapshot: reading a player record creates nothing", !gatherCreatedAVault,
                         gatherCreatedAVault ? "the gather left a vault behind - reading must not create" : probe));
            if (included == null) return results;

            var missing = RequiredKeys.Where(k => !included.Contains(k, StringComparer.Ordinal)).ToList();
            results.Add(("Snapshot: player record covers every store", missing.Count == 0,
                missing.Count == 0 ? $"{RequiredKeys.Length} required key(s) present"
                                   : "MISSING from the player snapshot: " + string.Join(", ", missing)));

            // "mail" means the notice queue in archived records, so reusing it would change what they mean.
            results.Add(("Snapshot: no ambiguous 'mail' key", !included.Contains("mail", StringComparer.Ordinal),
                included.Contains("mail", StringComparer.Ordinal)
                    ? "'mail' is ambiguous - use notifications / player_mail"
                    : "notifications + player_mail are distinct"));

            string holder = "selftest_snap_" + System.Guid.NewGuid().ToString("N").Substring(0, 8);
            try
            {
                bool seeded = Features.Treasury.TreasuryStore.DepositSilver(holder, 7, "selftest seed");
                string json = Features.Treasury.TreasuryStore.LegacyJson();
                bool whole = seeded && json.Contains(Features.Treasury.TreasuryStore.PersonalKeyFor(holder))
                          && KmhIlReader.CallsMadeBy("KMHServerAddon.Persistence.KmhSnapshot", "SnapshotServer").Contains("LegacyJson");
                results.Add(("Snapshot: a server snapshot carries every vault, not the treasury's index file", whole,
                             whole ? "" : "A SERVER SNAPSHOT WOULD HOLD NO VAULTS"));
            }
            finally { Features.Treasury.TreasuryStore.PurgeOwnerForTest(holder); }

            string discord = "{\"Bot\":{\"Token\":\"MTIzNDU2Nzg5MDEy.selftest.snaptoken\"},\"Channels\":{\"Chat\":\"123\"}}";
            string masked = KmhRedact.Json(discord);
            bool tokenGone = !masked.Contains("selftest.snaptoken") && masked.Contains("\"Chat\"");
            bool rules = !Persistence.KmhSnapshot.IncludedInServerSnapshot("Identity/DirectoryKey")
                      && !Persistence.KmhSnapshot.IncludedInServerSnapshot("Identity/GlobalState")
                      && Persistence.KmhSnapshot.IncludedInServerSnapshot("Config/Discord")
                      && Persistence.KmhSnapshot.IncludedInServerSnapshot("Players/PlayerStats")
                      && Persistence.KmhSnapshot.RedactedInServerSnapshot("Config/Discord")
                      && !Persistence.KmhSnapshot.RedactedInServerSnapshot("Players/PlayerStats");
            List<string> snapCalls = KmhIlReader.CallsMadeBy("KMHServerAddon.Persistence.KmhSnapshot", "SnapshotServer");
            bool wired = snapCalls.Contains("IncludedInServerSnapshot") && snapCalls.Contains("RedactedInServerSnapshot") && snapCalls.Contains("Json");
            results.Add(("Snapshot: a server snapshot masks config secrets and leaves the server's identity keys out",
                         tokenGone && rules && wired, $"tokenMasked={tokenGone} rules={rules} wired={wired}"));

            return results;
        }

        // Stable, and carries the marker the boot sweep uses to clear rows left by older random-name probes.
        internal const string ProbeUser = "__kmh_snapshot_probe__diag";

        private static void Cleanup(string probe)
            => Features.Treasury.TreasuryStore.TryRemoveEmptyVault(
                   Features.Treasury.TreasuryStore.ResolveOwnerKeyFor(probe));
    }
}
