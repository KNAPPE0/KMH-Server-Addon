using System;
using System.Collections.Generic;
using KMHServerAddon.Features.Treasury;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Maintenance
{
    // Runs the real stores against a write that fails on demand: a full or read-only KMH-Data never shows up in a green suite.
    internal static class KmhDurabilitySelfTest
    {
        private static string ScratchFile => System.IO.Path.Combine(KmhDataPaths.Folder, ".kmh-durability-probe.json");

        private static int ItemCount(string who, string def)
        {
            var s = TreasuryStore.GetSnapshotFor(who);
            return s != null && s.Items.TryGetValue(def, out int n) ? n : 0;
        }

        private static int TxnCount(string who) => TreasuryStore.GetSnapshotFor(who)?.RecentTransactions?.Count ?? 0;

        // TreasuryFile stands for the whole vault store folder.
        private static IDisposable FailWrites(string file)
            => JsonFileStore.FailWritesForTest(p => p == file || (file == KmhDataPaths.TreasuryFile && KmhDataPaths.IsTreasuryStorePath(p)) ? "injected: disk full" : null);

        private static byte[] ReadOrNull(string path)
        {
            try { return System.IO.File.Exists(path) ? System.IO.File.ReadAllBytes(path) : null; }
            catch (Exception) { return null; }
        }

        // Null means the file was absent before the probe, so leaving one behind would seed a fake identity.
        private static void RestoreOrDelete(string path, byte[] was)
        {
            try
            {
                if (was != null) System.IO.File.WriteAllBytes(path, was);
                else if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
            }
            catch (Exception) { }
        }

        private static string VaultFileOf(string user)
            => System.IO.Path.Combine(KmhDataPaths.TreasuryVaultDir, TreasuryVaultFiles.FileFor(TreasuryStore.PersonalKeyFor(user)));

        private static string NewUser(string tag) => "selftest_" + tag + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);

        private static long WorldWrites()
        {
            foreach (JsonFileStore.StoreStats s in JsonFileStore.StatsSnapshot())
                if (string.Equals(s.File, System.IO.Path.GetFileName(KmhDataPaths.WorldFile), StringComparison.OrdinalIgnoreCase))
                    return System.Threading.Interlocked.Read(ref s.Saves);
            return 0;
        }

        private static Newtonsoft.Json.Linq.JObject WorldQuestOnDisk(long id)
        {
            var file = Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(KmhDataPaths.WorldFile));
            foreach (Newtonsoft.Json.Linq.JToken t in (file["Quests"] as Newtonsoft.Json.Linq.JArray) ?? new Newtonsoft.Json.Linq.JArray())
                if ((long?)t["id"] == id) return (Newtonsoft.Json.Linq.JObject)t;
            return null;
        }

        private static int TallyOnDisk(long id, string who) => (int?)WorldQuestOnDisk(id)?["contributors"]?[who] ?? 0;

        private static void VaultStore(Action<string, Func<(bool ok, string detail)>> Check)
        {
            Check("Treasury store: a commit serializes and writes only the vault it touched", () =>
            {
                string a = NewUser("vsa"), b = NewUser("vsb");
                try
                {
                    if (!TreasuryStore.DepositSilver(a, 10) || !TreasuryStore.DepositSilver(b, 10)) return (false, "could not seed the vaults");
                    TreasuryStore.SaveToDisk();
                    byte[] bBefore = ReadOrNull(VaultFileOf(b));
                    bool deposited = TreasuryStore.DepositSilver(a, 5);
                    int serialized = TreasuryVaultFiles.SerializedLastForTest;
                    byte[] bAfter = ReadOrNull(VaultFileOf(b));
                    bool bSame = bBefore != null && bAfter != null && System.Linq.Enumerable.SequenceEqual(bBefore, bAfter);
                    bool aWritten = (System.IO.File.ReadAllText(VaultFileOf(a)).Contains("\"silver_balance\": 15"));
                    return (deposited && serialized == 1 && bSame && aWritten, $"serialized={serialized} otherFileUnchanged={bSame} ownFileWritten={aWritten}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(a); TreasuryStore.PurgeOwnerForTest(b); }
            });

            Check("Treasury store: sweeps that change nothing, and the periodic check, never make a commit compare every vault", () =>
            {
                string a = NewUser("vsw"), b = NewUser("vsx"), c = NewUser("vsy");
                int hadSlice = TreasuryStore.CheckSlice;
                try
                {
                    if (!TreasuryStore.DepositSilver(a, 5) || !TreasuryStore.DepositSilver(b, 5) || !TreasuryStore.DepositSilver(c, 5))
                        return (false, "could not seed the vaults");
                    TreasuryStore.SweepStalePendingDeposits(120);
                    TreasuryStore.CompactFungiblePayloads();
                    TreasuryStore.RevertPendingGuildDonations("selftest-no-such-guild");
                    TreasuryStore.PruneUnusedVaults();
                    TreasuryStore.AllPendingTakes();
                    bool deposited = TreasuryStore.DepositSilver(a, 1);
                    int afterSweeps = TreasuryVaultFiles.SerializedLastForTest;
                    TreasuryStore.CheckSlice = 2;
                    TreasuryStore.CheckPersisted();
                    int checkedNow = TreasuryVaultFiles.SerializedLastForTest;
                    bool ok = deposited && afterSweeps == 1 && checkedNow == 2;
                    return (ok, $"commitAfterSweepsCompared={afterSweeps} periodicCheckCompared={checkedNow} (slice 2)");
                }
                finally
                {
                    TreasuryStore.CheckSlice = hadSlice;
                    TreasuryStore.PurgeOwnerForTest(a); TreasuryStore.PurgeOwnerForTest(b); TreasuryStore.PurgeOwnerForTest(c);
                }
            });

            Check("Treasury store: owing and settling a house fee compare no vault at all", () =>
            {
                string a = NewUser("vfa"), b = NewUser("vfb");
                string marker = "selftest-fee-" + Guid.NewGuid().ToString("N");
                try
                {
                    if (!TreasuryStore.DepositSilver(a, 5) || !TreasuryStore.DepositSilver(b, 5)) return (false, "could not seed the vaults");
                    TreasuryStore.SaveToDisk();
                    bool owed = TreasuryStore.OweHouseFee(marker, 3, a, "selftest fee");
                    int oweCompared = TreasuryVaultFiles.SerializedLastForTest;
                    int paid = TreasuryStore.SettleOwedFees(new[] { marker });
                    int settleCompared = TreasuryVaultFiles.SerializedLastForTest;
                    bool ok = owed && paid == 1 && oweCompared == 0 && settleCompared == 0;
                    return (ok, $"owed={owed} paid={paid} vaults compared: owing={oweCompared} settling={settleCompared}");
                }
                finally
                {
                    TreasuryStore.ForgetOwedFeesForTest("selftest-fee-");
                    Features.Marketplace.MarketplaceStore.TryDebitHousePoolOnce(marker + ":selftest-undo", 3, "selftest undo");
                    TreasuryStore.PurgeOwnerForTest(a); TreasuryStore.PurgeOwnerForTest(b);
                }
            });

            Check("Treasury store: a restart followed by a full save rewrites no vault file", () =>
            {
                string a = NewUser("vsl");
                try
                {
                    if (!TreasuryStore.DepositItem(a, "Steel", 3) || !TreasuryStore.DepositSilver(a, 7)) return (false, "could not seed the vault");
                    TreasuryStore.SaveToDisk();
                    TreasuryStore.LoadFromDisk();
                    bool saved = TreasuryStore.SaveToDisk();
                    int wrote = TreasuryVaultFiles.WroteLastForTest, compared = TreasuryVaultFiles.SerializedLastForTest;
                    return (saved && wrote == 0 && compared > 0, $"saved={saved} compared={compared} filesRewritten={wrote}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(a); }
            });

            Check("Treasury store: saved gear is written once, kept out of the vault file, and back after a restart", () =>
            {
                string a = NewUser("vsg");
                string blob = "<thing><def>Steel</def><id>Steel" + Guid.NewGuid().ToString("N") + "</id></thing>";
                try
                {
                    TreasuryStore.SeedSavedForTest(a, blob, 1, pending: false);
                    if (!TreasuryStore.DepositSilver(a, 1)) return (false, "could not commit the seeded vault");
                    string hash = TreasuryVaultFiles.HashOf(blob);
                    string blobPath = TreasuryVaultFiles.BlobPath(hash);
                    string vaultText = System.IO.File.ReadAllText(VaultFileOf(a));
                    bool apart = System.IO.File.Exists(blobPath) && !vaultText.Contains("<thing>") && vaultText.Contains(TreasuryVaultFiles.BlobToken + hash);
                    DateTime blobTime = System.IO.File.GetLastWriteTimeUtc(blobPath);
                    bool second = TreasuryStore.DepositSilver(a, 1);
                    bool once = second && System.IO.File.GetLastWriteTimeUtc(blobPath) == blobTime;
                    TreasuryStore.LoadFromDisk();
                    bool back = TreasuryStore.StoredPayloadsForTest(a).Exists(p => p.ScribeXml == blob) && TreasuryStore.GetPersonalSilver(a) == 2;
                    return (apart && once && back, $"outOfVaultFile={apart} secondCommit={second} notRewritten={once} restoredAfterRestart={back}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(a); }
            });

            // Every distinct saved item gets its own file name, so a write gate kept per deleted name grows for the whole run.
            Check("Treasury store: a saved-gear file the sweep removes leaves no write gate or sequence entry behind", () =>
            {
                string a = NewUser("vsf");
                string blob = "<thing><def>Steel</def><id>Steel" + Guid.NewGuid().ToString("N") + "</id></thing>";
                string blobPath = TreasuryVaultFiles.BlobPath(TreasuryVaultFiles.HashOf(blob));
                try
                {
                    TreasuryStore.SeedSavedForTest(a, blob, 1, pending: false);
                    if (!TreasuryStore.DepositSilver(a, 1)) return (false, "could not commit the seeded vault");
                    bool tracked = System.IO.File.Exists(blobPath) && JsonFileStore.TracksPathForTest(blobPath);
                    TreasuryStore.PurgeOwnerForTest(a);
                    System.IO.File.SetLastWriteTimeUtc(blobPath, DateTime.UtcNow - TimeSpan.FromHours(3));
                    TreasuryStore.SweepUnusedBlobs();
                    bool swept = !System.IO.File.Exists(blobPath);
                    bool forgotten = !JsonFileStore.TracksPathForTest(blobPath);
                    return (tracked && swept && forgotten, $"trackedWhileWritten={tracked} swept={swept} forgottenAfterSweep={forgotten}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(a); }
            });

            Check("Treasury store: a commit across files that stops part-way is finished from its journal at the next start", () =>
            {
                string a = NewUser("vsj");
                string vaultFile = VaultFileOf(a);
                string feePrefix = "fee:" + TreasuryStore.PersonalKeyFor(a) + ":";
                try
                {
                    if (!TreasuryStore.DepositSilver(a, 10)) return (false, "could not seed the vault");
                    long poolBefore = Features.Marketplace.MarketplaceStore.HousePoolBalance();
                    bool committed;
                    using (JsonFileStore.FailWritesForTest(p => string.Equals(p, vaultFile, StringComparison.OrdinalIgnoreCase) ? "injected: disk full" : null))
                        committed = TreasuryStore.DepositSilverOwingFee(a, 50, 5, "selftest fee");
                    bool journalLeft = System.IO.File.Exists(KmhDataPaths.TreasuryJournalFile);
                    bool fileStale = !System.IO.File.ReadAllText(vaultFile).Contains("\"silver_balance\": 60");
                    JsonFileStore.ClearFailureStateForTest();
                    TreasuryStore.LoadFromDisk();
                    long silver = TreasuryStore.GetPersonalSilver(a);
                    int owed = TreasuryStore.OwedFeeCountForTest(feePrefix);
                    long pooled = Features.Marketplace.MarketplaceStore.HousePoolBalance() - poolBefore;
                    // Settled right after the commit, so the fee is either still owed or pooled, never both or neither.
                    bool feeOnce = (owed == 1 && pooled == 0) || (owed == 0 && pooled == 5);
                    bool replayed = !System.IO.File.Exists(KmhDataPaths.TreasuryJournalFile);
                    bool whole = silver == 60 && feeOnce && replayed;
                    return (committed && journalLeft && fileStale && whole,
                            $"committed={committed} journalKept={journalLeft} vaultFileBehind={fileStale} afterRestart: silver={silver} owedFees={owed} pooled={pooled} journalGone={replayed}");
                }
                finally { TreasuryStore.ForgetOwedFeesForTest(feePrefix); TreasuryStore.PurgeOwnerForTest(a); TreasuryStore.SaveToDisk(); }
            });

            Check("Treasury store: a vault removed by a commit that stops part-way stays removed after the next commit and a restart", () =>
            {
                string a = NewUser("vsd"), guild = NewUser("vsdg");
                string aFile = VaultFileOf(a);
                try
                {
                    if (!TreasuryStore.DepositSilver(a, 5)) return (false, "could not seed the vault");
                    TreasuryStore.PutVaultForTest(guild, 3);
                    TreasuryStore.SaveToDisk();
                    TreasuryStore.PurgeOwnerForTest(a);
                    TreasuryStore.PutVaultForTest(guild, 4);
                    bool saved;
                    using (JsonFileStore.FailWritesForTest(p => string.Equals(p, aFile, StringComparison.OrdinalIgnoreCase) ? "injected: file in use" : null))
                        saved = TreasuryStore.SaveToDisk();
                    bool stuck = System.IO.File.Exists(aFile);
                    JsonFileStore.ClearFailureStateForTest();
                    TreasuryStore.PutVaultForTest(guild, 5);
                    TreasuryStore.SaveToDisk();
                    TreasuryStore.LoadFromDisk();
                    bool gone = !System.IO.File.Exists(aFile) && !TreasuryStore.HasVaultForTest(TreasuryStore.PersonalKeyFor(a));
                    return (saved && stuck && gone, $"saved={saved} deleteBlocked={stuck} fileGone={!System.IO.File.Exists(aFile)} vaultGone={!TreasuryStore.HasVaultForTest(TreasuryStore.PersonalKeyFor(a))}");
                }
                finally { JsonFileStore.ClearFailureStateForTest(); TreasuryStore.PurgeOwnerForTest(a); TreasuryStore.PurgeOwnerForTest(guild); TreasuryStore.SaveToDisk(); }
            });

            Check("Treasury store: a refused commit's rollback keeps item names case-insensitive", () =>
            {
                string a = NewUser("vsr");
                try
                {
                    if (!TreasuryStore.DepositItem(a, "Steel", 5)) return (false, "could not seed the vault");
                    bool refused;
                    using (FailWrites(KmhDataPaths.TreasuryFile))
                        refused = !TreasuryStore.DepositItem(a, "Steel", 1);
                    JsonFileStore.ClearFailureStateForTest();
                    bool lower = TreasuryStore.WithdrawItem(a, "steel", 1);
                    return (refused && lower, $"refused={refused} withdrawByOtherCase={lower}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(a); }
            });

            Check("Treasury store: a single file moves to one file per vault, and any other single file beside the store is refused", () =>
            {
                string dir = KmhDataPaths.TreasuryDir, id = Guid.NewGuid().ToString("N").Substring(0, 8);
                string aside = dir + ".selftest-aside-" + id, ua = NewUser("vsm"), guild = "selftest_guild_" + id;
                string blob = "<thing><def>Steel</def><id>Steel" + id + "</id></thing>";
                string markerWas = JsonFileStore.DamageMarkerOverrideForTest;
                string marker = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kmh-vs-damaged-" + id + ".txt");
                string Legacy(int silver) => JsonFileStore.ToJson(new
                {
                    Vaults = new[]
                    {
                        new Features.Treasury.Dto.TreasurySnapshot { OwnerKey = TreasuryStore.PersonalKeyFor(ua), SilverBalance = silver,
                            Items = new Dictionary<string, int> { ["Steel"] = 4 },
                            ItemPayloads = new List<Items.KmhThingPayload> { new Items.KmhThingPayload { DefName = "Steel", StackCount = 1, ScribeXml = blob } } },
                        new Features.Treasury.Dto.TreasurySnapshot { OwnerKey = guild, IsGuildOwned = true, SilverBalance = 456 },
                    },
                    HandOvers = new Dictionary<string, long> { ["selftest-handover-" + id] = 7 },
                });
                TreasuryStore.SaveToDisk();
                System.IO.Directory.Move(dir, aside);
                try
                {
                    JsonFileStore.DamageMarkerOverrideForTest = marker;
                    System.IO.Directory.CreateDirectory(dir);
                    System.IO.File.WriteAllText(KmhDataPaths.TreasuryFile, Legacy(123));
                    TreasuryStore.LoadFromDisk();
                    bool moved = System.IO.File.Exists(KmhDataPaths.TreasuryMetaFile) && TreasuryVaultFiles.IsDowngradeGuard(KmhDataPaths.TreasuryFile)
                              && System.IO.Directory.GetFiles(dir, "Treasury.json.v1-*.migrated").Length == 1
                              && System.IO.Directory.GetFiles(KmhDataPaths.TreasuryVaultDir, "*.json").Length == 2
                              && TreasuryStore.GetPersonalSilver(ua) == 123 && TreasuryStore.GetGuildSilver(guild) == 456;
                    TreasuryStore.LoadFromDisk();
                    bool reloaded = TreasuryStore.GetPersonalSilver(ua) == 123 && ItemCount(ua, "steel") == 4
                                 && TreasuryStore.StoredPayloadsForTest(ua).Exists(p => p.ScribeXml == blob);
                    // The note an older build trips on: v1.4.0 passes it by, adopts nothing from it, and no reader of a
                    // treasury object can parse it (v1.3.1.1's corrupt path writes DAMAGED.txt and refuses value moves).
                    bool olderCannotParse;
                    try { Newtonsoft.Json.JsonConvert.DeserializeObject<Features.Treasury.Dto.TreasurySnapshot>(System.IO.File.ReadAllText(KmhDataPaths.TreasuryFile)); olderCannotParse = false; }
                    catch (Newtonsoft.Json.JsonException) { olderCannotParse = true; }
                    // Beside the note, a missing vault store is still reported missing: the note is not an older treasury.
                    bool storeStillWatched = false;
                    foreach (KmhDataPaths.DataFile f in KmhDataPaths.KnownDataFiles) if (f.Label == "Treasury") storeStillWatched = !f.AbsentIsNormal;
                    bool guardInert = !System.IO.File.Exists(marker) && !TreasuryStore.ImportLegacy(out string guardMsg)
                                   && TreasuryStore.GetPersonalSilver(ua) == 123 && olderCannotParse && storeStillWatched;
                    // What an older build refused on this data saves at its stop: adopting it would empty every vault.
                    System.IO.File.WriteAllText(KmhDataPaths.TreasuryFile, "{ \"Vaults\": [], \"HandOvers\": {}, \"OwedFees\": {}, \"FeeReturns\": {} }");
                    bool emptyRefused = !TreasuryStore.ImportLegacy(out string emptyMsg) && TreasuryStore.GetPersonalSilver(ua) == 123
                                     && (emptyMsg ?? "").Contains("holds no vaults");
                    guardInert &= emptyRefused;

                    System.IO.File.WriteAllText(KmhDataPaths.TreasuryFile, Legacy(999));
                    TreasuryStore.LoadFromDisk();
                    bool refused = TreasuryStore.GetPersonalSilver(ua) == 123 && System.IO.File.Exists(marker)
                                && System.IO.File.ReadAllText(marker).Contains("older build");
                    bool adopted = TreasuryStore.ImportLegacy(out string msg) && TreasuryStore.GetPersonalSilver(ua) == 999;
                    // The set-aside store keeps its own saved gear, or the next blob cleanup deletes what only it names.
                    bool blobsKept = System.IO.Directory.GetDirectories(KmhDataPaths.Folder, "Treasury.store-before-import-*")
                        .Any(d => System.IO.Directory.Exists(System.IO.Path.Combine(d, "Blobs"))
                               && System.IO.Directory.GetFiles(System.IO.Path.Combine(d, "Blobs"), "*", System.IO.SearchOption.AllDirectories).Length > 0);
                    return (moved && reloaded && guardInert && refused && adopted && blobsKept,
                        $"migrated={moved} reloaded={reloaded} downgradeGuardInert={guardInert} strangerRefused={refused} importAdopts={adopted} setAsideKeepsBlobs={blobsKept} ({msg})");
                }
                finally
                {
                    JsonFileStore.DamageMarkerOverrideForTest = markerWas;
                    try { System.IO.File.Delete(marker); } catch { }
                    try { System.IO.Directory.Delete(dir, true); } catch { }
                    foreach (string d in System.IO.Directory.GetDirectories(KmhDataPaths.Folder, "Treasury.store-before-import-*"))
                        try { System.IO.Directory.Delete(d, true); } catch { }
                    System.IO.Directory.Move(aside, dir);
                    TreasuryStore.LoadFromDisk();
                }
            });

            // A server where nobody ever used the treasury: production Vanilla's data crashed the boot here.
            Check("Treasury store: a single file with no vault moves too, and the start goes on", () =>
            {
                string dir = KmhDataPaths.TreasuryDir, aside = dir + ".selftest-aside-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                TreasuryStore.SaveToDisk();
                System.IO.Directory.Move(dir, aside);
                try
                {
                    System.IO.Directory.CreateDirectory(dir);
                    System.IO.File.WriteAllText(KmhDataPaths.TreasuryFile, "{ \"Vaults\": [], \"HandOvers\": {}, \"OwedFees\": {}, \"FeeReturns\": {} }");
                    TreasuryStore.LoadFromDisk();
                    bool moved = System.IO.File.Exists(KmhDataPaths.TreasuryMetaFile) && TreasuryVaultFiles.IsDowngradeGuard(KmhDataPaths.TreasuryFile)
                              && System.IO.Directory.GetFiles(dir, "Treasury.json.v1-*.migrated").Length == 1;
                    bool saves = TreasuryStore.SaveToDisk();
                    TreasuryStore.LoadFromDisk();
                    bool reloaded = System.IO.File.Exists(KmhDataPaths.TreasuryMetaFile) && TreasuryVaultFiles.IsDowngradeGuard(KmhDataPaths.TreasuryFile);
                    return (moved && saves && reloaded, $"migrated={moved} saves={saves} reloaded={reloaded}");
                }
                finally
                {
                    try { System.IO.Directory.Delete(dir, true); } catch { }
                    System.IO.Directory.Move(aside, dir);
                    TreasuryStore.LoadFromDisk();
                }
            });

            Check("Treasury store: a vault file the start could not read stops treasury writes, and the cleanup keeps the gear it names", () =>
            {
                string a = NewUser("vsu"), b = NewUser("vsv");
                string blob = "<thing><def>Steel</def><id>Steel" + Guid.NewGuid().ToString("N") + "</id></thing>";
                string aFile = VaultFileOf(a);
                try
                {
                    TreasuryStore.SeedSavedForTest(a, blob, 1, pending: false);
                    if (!TreasuryStore.DepositSilver(a, 1) || !TreasuryStore.DepositSilver(b, 5)) return (false, "could not seed the vaults");
                    string blobPath = TreasuryVaultFiles.BlobPath(TreasuryVaultFiles.HashOf(blob));
                    System.IO.File.SetLastWriteTimeUtc(blobPath, DateTime.UtcNow - TimeSpan.FromHours(3));
                    byte[] aWas = System.IO.File.ReadAllBytes(aFile);
                    JsonFileStore.ReadFailureForTest = p => string.Equals(p, aFile, StringComparison.OrdinalIgnoreCase);
                    try { TreasuryStore.LoadFromDisk(); }
                    finally { JsonFileStore.ReadFailureForTest = null; }
                    bool unread = !TreasuryStore.HasVaultForTest(TreasuryStore.PersonalKeyFor(a));
                    bool refused = !TreasuryStore.DepositSilver(b, 1);
                    int swept = TreasuryStore.SweepUnusedBlobs();
                    bool kept = swept == 0 && System.IO.File.Exists(blobPath);
                    bool untouched = System.Linq.Enumerable.SequenceEqual(System.IO.File.ReadAllBytes(aFile), aWas);
                    bool reported = JsonFileStore.DamageReported(out _);
                    return (unread && refused && kept && untouched && reported,
                            $"vaultUnread={unread} writeRefused={refused} swept={swept} gearKept={kept} fileUntouched={untouched} reported={reported}");
                }
                finally
                {
                    JsonFileStore.ClearReadBlockedForTest();
                    TreasuryStore.LoadFromDisk();
                    TreasuryStore.PurgeOwnerForTest(a); TreasuryStore.PurgeOwnerForTest(b); TreasuryStore.SaveToDisk();
                }
            });

            // Read-blocked on the upgrade start: a meta file written anyway made the next start call Treasury.json foreign.
            Check("Treasury store: a single file the move could not read leaves no store behind, so the next start moves it", () =>
            {
                string dir = KmhDataPaths.TreasuryDir, id = Guid.NewGuid().ToString("N").Substring(0, 8);
                string aside = dir + ".selftest-aside-" + id, ua = NewUser("vsb");
                TreasuryStore.SaveToDisk();
                System.IO.Directory.Move(dir, aside);
                try
                {
                    System.IO.Directory.CreateDirectory(dir);
                    System.IO.File.WriteAllText(KmhDataPaths.TreasuryFile, JsonFileStore.ToJson(new
                    {
                        Vaults = new[] { new Features.Treasury.Dto.TreasurySnapshot { OwnerKey = TreasuryStore.PersonalKeyFor(ua), SilverBalance = 77 } },
                    }));
                    bool saved;
                    JsonFileStore.ReadFailureForTest = p => string.Equals(p, KmhDataPaths.TreasuryFile, StringComparison.OrdinalIgnoreCase);
                    try { TreasuryStore.LoadFromDisk(); saved = TreasuryStore.SaveToDisk(); }
                    finally { JsonFileStore.ReadFailureForTest = null; }
                    bool noStore = !saved && !System.IO.File.Exists(KmhDataPaths.TreasuryMetaFile) && System.IO.File.Exists(KmhDataPaths.TreasuryFile);
                    JsonFileStore.ClearReadBlockedForTest();
                    TreasuryStore.LoadFromDisk();
                    bool moved = TreasuryStore.GetPersonalSilver(ua) == 77 && System.IO.File.Exists(KmhDataPaths.TreasuryMetaFile);
                    return (noStore && moved, $"blockedStartWroteNothing={noStore} nextStartMoved={moved}");
                }
                finally
                {
                    JsonFileStore.ClearReadBlockedForTest();
                    try { System.IO.Directory.Delete(dir, true); } catch { }
                    System.IO.Directory.Move(aside, dir);
                    TreasuryStore.LoadFromDisk();
                }
            });

            Check("Treasury store: a backup copies the vault files under the treasury lock, as one point in time", () =>
            {
                bool locked = KmhIlReader.CallsMadeBy("KMHServerAddon.Persistence.KmhDataBackup", "CopyLocked").Contains("WithStoreLock");
                return (locked, locked ? "" : "THE BACKUP COPIES VAULT FILES WHILE COMMITS LAND");
            });

            // A flush before the gate adds no coherence, only a second write of every store.
            Check("Backups: 'kmh backup' and the scheduled copy flush every store once, inside the backup's own gate", () =>
            {
                List<string> cmd = KmhIlReader.CallsMadeBy("KMHServerAddon.AdminCommands.KmhServerCommands", "Backup");
                List<string> tick = KmhIlReader.CallsMadeBy("KMHServerAddon.Persistence.KmhDataBackup", "ScheduledTick");
                List<string> core = KmhIlReader.CallsMadeBy("KMHServerAddon.Persistence.KmhDataBackup", "TryCreateCore");
                bool ok = cmd.Contains("TryCreate") && !cmd.Contains("FlushAll") && tick.Contains("TryCreate") && !tick.Contains("FlushAll")
                       && core.Contains("FlushAll");
                return (ok, $"commandFlushesFirst={cmd.Contains("FlushAll")} scheduledFlushesFirst={tick.Contains("FlushAll")} "
                          + $"backupFlushesUnderItsGate={core.Contains("FlushAll")} commandBacksUp={cmd.Contains("TryCreate")}");
            });

            // A reset's moves are not counted, so only skipping keeps a scheduled copy from catching one half done;
            // snapshots wait for counted moves as a backup does.
            Check("Backups: a scheduled copy skips a running reset, and snapshots wait for moves in flight", () =>
            {
                List<string> tick = KmhIlReader.CallsMadeBy("KMHServerAddon.Persistence.KmhDataBackup", "ScheduledTick");
                bool skips = tick.Contains("get_Running") && tick.Contains("get_InProgress");
                string who = NewUser("snapwait");
                TimeSpan had = KmhDataBackup.QuiesceWait;
                var started = new System.Threading.ManualResetEventSlim(false);
                var release = new System.Threading.ManualResetEventSlim(false);
                var t = new System.Threading.Thread(() =>
                {
                    using (KmhValueOps.Begin(KmhIngress.Sdk, out _)) { started.Set(); release.Wait(10000); }
                }) { IsBackground = true };
                string serverDir = null, playerDir = null;
                bool serverWarned, playerWarned;
                try
                {
                    t.Start(); started.Wait(5000);
                    KmhDataBackup.QuiesceWait = TimeSpan.FromMilliseconds(200);
                    KmhSnapshot.SnapshotServer("", null, out serverDir, out _);
                    KmhSnapshot.SnapshotPlayer(who, "", null, out playerDir, out _);
                    bool Warned(string dir, string manifest) => dir != null && System.IO.File.Exists(System.IO.Path.Combine(dir, manifest))
                        && System.IO.File.ReadAllText(System.IO.Path.Combine(dir, manifest)).Contains("value move was still running");
                    serverWarned = Warned(serverDir, "kmh_server_manifest.json");
                    playerWarned = Warned(playerDir, "kmh_player_manifest.json");
                }
                finally
                {
                    KmhDataBackup.QuiesceWait = had;
                    release.Set(); t.Join(5000);
                    foreach (string d in new[] { serverDir, playerDir }) if (d != null) try { System.IO.Directory.Delete(d, recursive: true); } catch { }
                    if (playerDir != null) try { System.IO.Directory.Delete(System.IO.Path.GetDirectoryName(playerDir)); } catch { }
                }
                bool waits = serverWarned && playerWarned;
                return (skips && waits, $"scheduledSkipsReset={skips} serverSnapshotWaited={serverWarned} playerSnapshotWaited={playerWarned}");
            });
        }

        public static List<(string, bool, string)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe)
            {
                try { (bool ok, string detail) = probe(); r.Add((name, ok, detail)); }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally { JsonFileStore.ClearFailureStateForTest(); }
            }
            VaultStore(Check);

            Check("Persistence: the big display stores are written without indentation and load back; other saves keep it", () =>
            {
                string who = NewUser("compact");
                const string guild = "selftest-compact-guild";
                try
                {
                    Features.Notifications.NotificationStore.Enqueue(who, "neutral", "compact", "probe");
                    Features.Guilds.Contributions.KmhGuildContributionLedger.RecordSilver(guild, who, 5, "selftest-compact");
                    bool saved = Features.PlayerStats.PlayerStatsStore.SaveToDisk() & Features.PlayerStats.PlayerStatsStore.SaveColonistsToDisk();
                    var indented = new List<string>();
                    foreach (string p in new[] { KmhDataPaths.NotificationsFile, KmhDataPaths.GuildContributionsFile, KmhDataPaths.PlayerStatsFile, KmhDataPaths.ColonistsFile })
                    {
                        string text = System.IO.File.ReadAllText(p);
                        Newtonsoft.Json.Linq.JToken.Parse(text);
                        if (text.Contains("\n")) indented.Add(System.IO.Path.GetFileName(p));
                    }
                    Features.Notifications.NotificationStore.LoadFromDisk();
                    Features.Guilds.Contributions.KmhGuildContributionLedger.LoadFromDisk();
                    bool reloaded = Features.Notifications.NotificationStore.PeekForUser(who).Count == 1
                                 && Features.Guilds.Contributions.KmhGuildContributionLedger.ForPlayer(guild, who).Count == 1;
                    bool otherIndented = JsonFileStore.Save(ScratchFile, new Dictionary<string, int> { { "probe", 1 } })
                                      && System.IO.File.ReadAllText(ScratchFile).Contains("\n");
                    bool ok = saved && indented.Count == 0 && reloaded && otherIndented;
                    return (ok, ok ? "four stores written on one line and read back, an ordinary save still indented"
                                  : $"saved={saved}, indented=[{string.Join(", ", indented)}], reloaded={reloaded}, otherIndented={otherIndented}");
                }
                finally
                {
                    Features.Notifications.NotificationStore.ClearUser(who);
                    try { System.IO.File.Delete(ScratchFile); } catch (Exception) { }
                }
            });

            Check("World: a hunt tally rides the next save, a reload before it is made good by the client's next count, and a completion is on disk before it pays", () =>
            {
                string who = NewUser("tally");
                Features.World.WorldConfig saved = Features.World.WorldConfig.Current;
                string stateAtPay = null;
                try
                {
                    var q = Features.World.WorldStore.CreateQuest(Features.World.Dto.ServerQuestDto.KindCooperative,
                        Features.World.Dto.ServerQuestDto.ObjHunt, "Muffalo", "selftest tally", "probe", 10, 100, 60);
                    long w0 = WorldWrites();
                    Features.World.WorldEngine.ApplyContribution(who, q.Id, 3);
                    bool notWritten = WorldWrites() == w0 && TallyOnDisk(q.Id, who) == 0 && Features.World.WorldStore.TallyUnsaved;

                    Features.World.WorldStore.LoadFromDisk();
                    bool reloadClean = !Features.World.WorldStore.TallyUnsaved;
                    Features.World.WorldEngine.ApplyContribution(who, q.Id, 4);
                    Features.World.WorldStore.FindQuest(q.Id).Contributors.TryGetValue(who, out int held);
                    using (FailWrites(KmhDataPaths.WorldFile)) Features.World.WorldStore.SaveIfTallied();
                    bool keptAfterFail = Features.World.WorldStore.TallyUnsaved;
                    Features.World.WorldStore.SaveIfTallied();
                    bool written = held == 4 && keptAfterFail && TallyOnDisk(q.Id, who) == 4 && !Features.World.WorldStore.TallyUnsaved;

                    Features.World.WorldConfig.ApplyForTest(new Features.World.WorldConfig
                    { WorldQuests = new Features.World.WorldQuestSettings { PayForSelfReported = true } });
                    Features.World.WorldEngine.AtDeliveryPhaseForTest = p =>
                    { if (p == "reward-paid" && stateAtPay == null) stateAtPay = (string)WorldQuestOnDisk(q.Id)?["state"] ?? "absent"; };
                    Features.World.WorldEngine.ApplyContribution(who, q.Id, 10);
                    bool paidAfterWrite = stateAtPay == Features.World.Dto.ServerQuestDto.StateCompleted;
                    bool scheduled = KmhIlReader.CallsMadeBy("KMHServerAddon.Maintenance.ExpirySweeper", "Start").Contains("SaveIfTallied");

                    bool ok = notWritten && reloadClean && written && paidAfterWrite && scheduled;
                    return (ok, ok ? "the tally waited for a save and survived a failed one, the next count restored it, the completion was on disk when it paid"
                                  : $"notWritten={notWritten}, reloadClean={reloadClean}, held={held}, keptAfterFail={keptAfterFail}, written={written}, stateAtPay={stateAtPay ?? "never paid"}, scheduled={scheduled}");
                }
                finally
                {
                    Features.World.WorldEngine.AtDeliveryPhaseForTest = null;
                    Features.World.WorldConfig.ApplyForTest(saved);
                    TreasuryStore.PurgeOwnerForTest(who);
                }
            });

            Check("World: a completion whose save fails is undone and pays nothing, so a crash and reload cannot pay the same quest twice", () =>
            {
                string a = NewUser("wqa"), b = NewUser("wqb");
                Features.World.WorldConfig saved = Features.World.WorldConfig.Current;
                try
                {
                    Features.World.WorldConfig.ApplyForTest(new Features.World.WorldConfig
                    { WorldQuests = new Features.World.WorldQuestSettings { PayForSelfReported = true } });
                    var q = Features.World.WorldStore.CreateQuest(Features.World.Dto.ServerQuestDto.KindCompetitive,
                        Features.World.Dto.ServerQuestDto.ObjHunt, "Muffalo", "selftest race", "probe", 2, 100, 60);
                    long a0 = TreasuryStore.GetPersonalSilver(a), b0 = TreasuryStore.GetPersonalSilver(b);
                    using (FailWrites(KmhDataPaths.WorldFile)) Features.World.WorldEngine.ApplyContribution(a, q.Id, 2);
                    var live = Features.World.WorldStore.FindQuest(q.Id);
                    bool open = live != null && live.State == Features.World.Dto.ServerQuestDto.StateActive
                             && !Features.World.WorldStore.PendingPayoutsCopy().ContainsKey(q.Id);
                    long paidA = TreasuryStore.GetPersonalSilver(a) - a0;

                    Features.World.WorldStore.LoadFromDisk();
                    Features.World.WorldEngine.ApplyContribution(b, q.Id, 2);
                    long paidB = TreasuryStore.GetPersonalSilver(b) - b0;
                    bool ok = open && paidA == 0 && paidB == 100;
                    return (ok, ok ? "the unsaved win paid nothing and left the quest open; after the reload one winner took the 100 pot once"
                                  : $"openAfterFailedSave={open}, paidBeforeReload={paidA}, paidAfterReload={paidB}, total={paidA + paidB} for a 100 pot");
                }
                finally
                {
                    Features.World.WorldConfig.ApplyForTest(saved);
                    TreasuryStore.PurgeOwnerForTest(a); TreasuryStore.PurgeOwnerForTest(b);
                }
            });

            Check("Persistence: a failed write is reported to its caller", () =>
            {
                using (JsonFileStore.FailWritesForTest(_ => "injected: disk full"))
                {
                    bool saved = JsonFileStore.Save(ScratchFile, new List<string> { "x" });
                    return (!saved, saved ? "Save returned true for a write that never happened" : "Save returned false");
                }
            });

            Check("Persistence: writes resume once the disk does", () =>
            {
                bool during, after;
                using (JsonFileStore.FailWritesForTest(_ => "injected: disk full"))
                    during = JsonFileStore.Save(ScratchFile, new List<string> { "x" });
                after = JsonFileStore.Save(ScratchFile, new List<string> { "x" });
                try { System.IO.File.Delete(ScratchFile); } catch { }
                return (!during && after, $"during={during} after={after} (expected false then true)");
            });

            // Returning silver to a guild vault is the one value path with no recovery hold behind it: the
            // vault is already debited, so a compensation that cannot be written destroys the silver outright.
            Check("Guild vault: a return that cannot be written is reported, not swallowed", () =>
            {
                string guild = "selftest_guild_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string founder = "selftest_gf_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                // A vault is credited only while its guild lives, so the fixture is a real guild.
                if (!Features.Guilds.GuildStore.CreateGuildAndJoinAsAdmin(founder, guild, out _)
                    || !TreasuryStore.DepositGuildSilver(guild, 500, "seed", "selftest seed"))
                    return (false, "could not seed the guild vault");

                bool returned, degraded;
                using (FailWrites(KmhDataPaths.TreasuryFile))
                {
                    returned = TreasuryStore.ReturnGuildSilver(guild, 100, "someone", "selftest return");
                    degraded = Maintenance.KmhMaintenanceGate.PersistenceDegraded;
                }
                JsonFileStore.ClearFailureStateForTest();
                Features.Guilds.GuildStore.Leave(founder, out _);
                TreasuryStore.PurgeOwnerForTest(founder);
                TreasuryStore.PurgeOwnerForTest(guild);

                // A silent false lets the silver vanish with nobody told.
                return (!returned && degraded, !returned && degraded
                    ? "refused and persistence degraded"
                    : $"returned={returned} degraded={degraded}");
            });

            Check("Site catalog: a save that fails is queued for the sweeper's retry, which writes it", () =>
            {
                JsonFileStore.ClearFailureStateForTest();
                bool refused, queued;
                using (FailWrites(KmhDataPaths.SiteCatalogFile))
                {
                    refused = !Features.Sites.SiteCatalogStore.SaveToDisk();
                    queued = ExpirySweeper.ShouldRetrySaves;
                }
                // What the sweeper runs when anything is unsaved; the catalog is one of its savers.
                bool covered = KmhDataFlush.CoveredTypes().Contains(typeof(Features.Sites.SiteCatalogStore));
                DateTime before = System.IO.File.Exists(KmhDataPaths.SiteCatalogFile) ? System.IO.File.GetLastWriteTimeUtc(KmhDataPaths.SiteCatalogFile) : DateTime.MinValue;
                System.Threading.Thread.Sleep(20);
                Maintenance.KmhDataFlush.FlushAll();
                bool written = System.IO.File.Exists(KmhDataPaths.SiteCatalogFile) && System.IO.File.GetLastWriteTimeUtc(KmhDataPaths.SiteCatalogFile) > before;
                bool ok = refused && queued && covered && written;
                return (ok, $"refused={refused} queuedForRetry={queued} inFlush={covered} writtenByRetry={written}");
            });

            // A season reset closes its journal on this count; a store counted as saved without asking revived last season.
            Check("Flush: every store reports its own write, so a refused one is never counted as saved", () =>
            {
                var failed = new List<string>();
                foreach (string path in new[] { KmhDataPaths.ReputationFile, KmhDataPaths.ChatModerationFile, KmhDataPaths.ItemLabelsFile })
                    using (FailWrites(path))
                        Maintenance.KmhDataFlush.FlushAll(e => failed.Add(e));
                JsonFileStore.ClearFailureStateForTest();
                bool named = failed.Exists(e => e.Contains("Reputation")) && failed.Exists(e => e.Contains("ChatModeration"))
                             && failed.Exists(e => e.Contains("ItemLabels"));
                return (named && failed.Count == 3, $"reported: {string.Join(" | ", failed)}");
            });

            // A boot that died after hooking the stop flush saved every store it had not loaded yet as empty.
            Check("Flush: while the start is still loading KMH-Data, no flush writes anything; once loaded, it saves", () =>
            {
                var said = new List<string>();
                int held, after;
                KmhDataFlush.HoldUntilLoaded();
                try { held = KmhDataFlush.FlushAll(said.Add); }
                finally { KmhDataFlush.StoresLoaded(); }
                after = KmhDataFlush.FlushAll(e => { });
                bool told = said.Count == 1 && said[0].Contains("not finished loading");
                return (held == 0 && told && after > 0, $"savedWhileLoading={held} told={told} savedAfter={after}");
            });

            // A start that died part-way through loading: an admin move or a pushed catalog would save an empty store.
            Check("Admin: a value move or a catalog save is refused while the start has not loaded KMH-Data", () =>
            {
                string who = NewUser("unloaded");
                var said = new List<string>();
                bool admitted, labelsSaved;
                KmhDataFlush.HoldUntilLoaded();
                try
                {
                    admitted = KmhAdmission.AllowsValueMutation(KmhIngress.Admin, out _);
                    AdminCommands.KmhServerCommands.Dispatch(new[] { "give-silver", who, "50" }, true, "console", said.Add, fromConsole: true);
                    // With guilds not loaded every guild vault looks orphaned, so a release would hand a live one away.
                    AdminCommands.KmhServerCommands.Dispatch(new[] { "orphans", "release-vault", "guild:selftest", who }, true, "console", said.Add, fromConsole: true);
                    AdminCommands.KmhServerCommands.Dispatch(new[] { "roadworks", "cancel", "1" }, true, "console", said.Add, fromConsole: true);
                    labelsSaved = Features.ItemLabels.ItemLabelCache.SaveToDisk();
                }
                finally { KmhDataFlush.StoresLoaded(); }
                long silver = TreasuryStore.GetPersonalSilver(who);
                TreasuryStore.PurgeOwnerForTest(who);
                int refused = said.FindAll(l => l.Contains("did not finish loading")).Count;
                return (!admitted && refused == 3 && silver == 0 && !labelsSaved,
                        $"admitted={admitted} commandsRefused={refused}/3 silver={silver} labelsSaved={labelsSaved} said: {string.Join(" | ", said)}");
            });

            Check("Flush: the start holds every flush from hooking the stop flush until its last store has loaded", () =>
            {
                List<string> calls = KmhIlReader.QualifiedCallsMadeBy("KMHServerAddon.Main_", "RunKmhBoot");
                int hold = calls.IndexOf("KmhDataFlush.HoldUntilLoaded"), hook = calls.IndexOf("Main_.RegisterShutdownFlush");
                int release = calls.IndexOf("KmhDataFlush.StoresLoaded"), firstLoad = calls.FindIndex(c => c.EndsWith("FromDisk", StringComparison.Ordinal));
                int lastLoad = calls.FindLastIndex(c => c.EndsWith("FromDisk", StringComparison.Ordinal));
                bool ok = hold >= 0 && hook > hold && firstLoad > hook && release > lastLoad;
                return (ok, $"hold={hold} hookStopFlush={hook} firstLoad={firstLoad} lastLoad={lastLoad} release={release}");
            });

            Check("Linked accounts: a re-link that cannot be saved keeps the link the disk still holds", () =>
            {
                string who = "selftest_relink_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                ulong first = 800_000_000_000_000_000UL + (ulong)(Guid.NewGuid().GetHashCode() & 0x7fffffff);
                if (!Features.LinkedAccounts.LinkedAccountsStore.SetLink(who, "first#0001", first, out string seedWhy))
                    return (false, "could not seed the link: " + seedWhy);

                bool relinked;
                using (FailWrites(KmhDataPaths.LinkedAccountsFile))
                    relinked = Features.LinkedAccounts.LinkedAccountsStore.SetLink(who, "second#0002", first + 1, out _);
                JsonFileStore.ClearFailureStateForTest();

                Features.LinkedAccounts.LinkedAccountsStore.TryGetLink(who, out string shown);
                ulong id = Features.LinkedAccounts.LinkedAccountsStore.DiscordIdFor(who);
                Features.LinkedAccounts.LinkedAccountsStore.Unlink(who);
                bool ok = !relinked && shown == "first#0001" && id == first;
                return (ok, $"relinked={relinked} shown={shown ?? "(none)"} id kept={id == first}");
            });

            Check("Mail: a purge that cannot be saved pays no return until it is written, then pays it once", () =>
            {
                string from = "selftest_mpurge_s_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string to = "selftest_mpurge_r_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (!TreasuryStore.DepositSilver(from, 1000, "selftest seed")) return (false, "could not seed the sender");
                long id = Features.Mail.MailStore.Send(from, to, "s", "b", 300, null, null, out _, out _, out string why);
                if (id == 0) return (false, "send: " + why);
                long sent = TreasuryStore.GetPersonalSilver(from);

                using (FailWrites(KmhDataPaths.MailFile)) Features.Mail.MailStore.PurgeUser(to);
                long unsaved = TreasuryStore.GetPersonalSilver(from);
                JsonFileStore.ClearFailureStateForTest();

                // The next successful write, then the boot, twice.
                Features.Mail.MailStore.SaveToDisk();
                Features.Mail.MailStore.RecoverPendingPayouts();
                Features.Mail.MailStore.RecoverPendingPayouts();
                long booted = TreasuryStore.GetPersonalSilver(from);
                TreasuryStore.PurgeOwnerForTest(from);
                TreasuryStore.PurgeOwnerForTest(to);
                bool ok = unsaved == sent && booted == sent + 300;
                return (ok, $"sender {sent} after sending, {unsaved} after the unsaved purge, {booted} after the boot");
            });

            Check("Mail: a send to a full inbox that cannot be saved puts back the message it evicted, attachment or not", () =>
            {
                string id = Guid.NewGuid().ToString("N").Substring(0, 8), to = "selftest_mfull_r_" + id;
                var field = typeof(Features.Mail.MailConfig).GetField("_current", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                Features.Mail.MailConfig had = Features.Mail.MailConfig.Current;
                var senders = new List<string>();
                for (int i = 0; i < 6; i++) senders.Add("selftest_mfull_s" + i + "_" + id);
                try
                {
                    Features.Mail.MailConfig small = KmhDeepCopy.Of(had);
                    small.MaxInboxPerUser = 5;
                    field.SetValue(null, small);
                    long oldest = 0;
                    for (int i = 0; i < 5; i++)
                    {
                        long m = Features.Mail.MailStore.Send(senders[i], to, "s", "b", 0, null, null, out _, out _, out string why);
                        if (m == 0) return (false, "seed send: " + why);
                        Features.Mail.MailStore.MarkRead(to, m);
                        if (i == 0) oldest = m;
                    }
                    long over;
                    using (FailWrites(KmhDataPaths.MailFile))
                        over = Features.Mail.MailStore.Send(senders[5], to, "over", "b", 0, null, null, out _, out _, out _);
                    JsonFileStore.ClearFailureStateForTest();
                    var inbox = Features.Mail.MailStore.BuildView(to).Inbox;
                    bool back = inbox.Exists(m => m.Id == oldest);
                    return (over == 0 && back && inbox.Count == 5, $"refused={over == 0} inbox={inbox.Count}/5 evictedMessageBack={back}");
                }
                finally
                {
                    JsonFileStore.ClearFailureStateForTest();
                    field.SetValue(null, had);
                    Features.Mail.MailStore.PurgeUser(to);
                    foreach (string s in senders) Features.Mail.MailStore.PurgeUser(s);
                }
            });

            Check("Treasury: a withdrawal that cannot be saved is not granted", () =>
            {
                string who = "selftest_durability_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (!TreasuryStore.DepositSilver(who, 1000, "selftest seed")) return (false, "could not seed the vault");
                long seeded = TreasuryStore.GetPersonalSilver(who);

                bool granted;
                using (FailWrites(KmhDataPaths.TreasuryFile))
                    granted = TreasuryStore.WithdrawSilver(who, 100, "selftest withdraw");

                long afterFail = TreasuryStore.GetPersonalSilver(who);
                TreasuryStore.PurgeOwnerForTest(who);
                // The disk still says 1000. Anything but a refusal here mints 100 silver on the next restart.
                return (!granted && afterFail == seeded,
                    !granted && afterFail == seeded
                        ? "refused, and the balance is back to what the disk holds"
                        : $"granted={granted}, memory={afterFail}, disk={seeded} - THIS DUPLICATES SILVER ON RESTART");
            });

            Check("Treasury: a deposit that cannot be saved is not acknowledged", () =>
            {
                string who = "selftest_durability_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (!TreasuryStore.DepositSilver(who, 500, "selftest seed")) return (false, "could not seed the vault");
                long seeded = TreasuryStore.GetPersonalSilver(who);

                bool ok;
                using (FailWrites(KmhDataPaths.TreasuryFile))
                    ok = TreasuryStore.DepositSilver(who, 250, "selftest deposit");

                long after = TreasuryStore.GetPersonalSilver(who);
                TreasuryStore.PurgeOwnerForTest(who);
                // A deposit reported as banked but not written is the loss half of the same bug.
                return (!ok && after == seeded,
                    !ok && after == seeded
                        ? "refused, so the client keeps the goods instead of trading them for nothing"
                        : $"ok={ok}, memory={after}, disk={seeded} - THIS LOSES A DEPOSIT ON RESTART");
            });

            Check("Treasury: an item withdrawal that cannot be saved is not granted", () =>
            {
                string who = "selftest_durability_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (!TreasuryStore.DepositItem(who, "Steel", 50, "selftest seed")) return (false, "could not seed the vault");
                int seeded = ItemCount(who, "Steel");

                bool granted;
                using (FailWrites(KmhDataPaths.TreasuryFile))
                    granted = TreasuryStore.WithdrawItem(who, "Steel", 20, "selftest withdraw");

                int after = ItemCount(who, "Steel");
                TreasuryStore.PurgeOwnerForTest(who);
                return (!granted && after == seeded,
                    !granted && after == seeded ? "refused, stack intact"
                                                : $"granted={granted}, memory={after}, disk={seeded} - THIS DUPLICATES ITEMS ON RESTART");
            });

            Check("Treasury: a guild withdrawal that cannot be saved is not granted", () =>
            {
                string guild = "selftest_guild_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string founder = "selftest_gf_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (!Features.Guilds.GuildStore.CreateGuildAndJoinAsAdmin(founder, guild, out _)
                    || !TreasuryStore.DepositGuildSilver(guild, 800, "selftest", "selftest seed")) return (false, "could not seed the vault");
                long seeded = TreasuryStore.GetGuildSilver(guild);

                bool granted;
                using (FailWrites(KmhDataPaths.TreasuryFile))
                    granted = TreasuryStore.WithdrawGuildSilver(guild, 300, "selftest", "selftest withdraw");

                long after = TreasuryStore.GetGuildSilver(guild);
                Features.Guilds.GuildStore.Leave(founder, out _);
                TreasuryStore.PurgeOwnerForTest(founder);
                TreasuryStore.PurgeOwnerForTest(guild);
                return (!granted && after == seeded,
                    !granted && after == seeded ? "refused, vault intact"
                                                : $"granted={granted}, memory={after}, disk={seeded}");
            });

            Check("Treasury: a refused move leaves no transaction behind", () =>
            {
                string who = "selftest_durability_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (!TreasuryStore.DepositSilver(who, 1000, "selftest seed")) return (false, "could not seed the vault");
                int before = TxnCount(who);

                using (FailWrites(KmhDataPaths.TreasuryFile))
                    TreasuryStore.WithdrawSilver(who, 100, "selftest withdraw");

                int after = TxnCount(who);
                TreasuryStore.PurgeOwnerForTest(who);
                // A ledger line for a move that was rolled back would read as a withdrawal the player never got.
                return (after == before, $"transactions {before} -> {after} (expected unchanged)");
            });

            Check("Marketplace: a post that cannot be saved returns the goods", () =>
            {
                string who = "selftest_durability_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (!TreasuryStore.DepositItem(who, "Steel", 100, "selftest seed")) return (false, "could not seed the vault");

                long id;
                string reason;
                using (FailWrites(KmhDataPaths.MarketplaceFile))
                    id = Features.Marketplace.MarketplaceStore.Post(who, "Steel", 40, 5, "public", 0, out reason);

                int stillHeld = ItemCount(who, "Steel");
                bool listed = Features.Marketplace.MarketplaceStore.HasSellerListings(who);
                TreasuryStore.PurgeOwnerForTest(who);
                // Escrow leaves the vault before the listing is written; an unwritten listing would burn it.
                return (id == 0 && !listed && stillHeld == 100,
                    id == 0 && !listed && stillHeld == 100
                        ? "no listing, and all 100 steel are back in the vault"
                        : $"id={id}, listed={listed}, held={stillHeld}/100 - THIS DESTROYS THE SELLER'S GOODS");
            });

            Check("Marketplace: a cancel that cannot be saved does not refund", () =>
            {
                string who = "selftest_durability_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (!TreasuryStore.DepositItem(who, "Steel", 100, "selftest seed")) return (false, "could not seed the vault");
                long id = Features.Marketplace.MarketplaceStore.Post(who, "Steel", 40, 5, "public", 0, out _);
                if (id == 0) return (false, "could not seed a listing");
                int afterPost = ItemCount(who, "Steel");

                bool cancelled;
                using (FailWrites(KmhDataPaths.MarketplaceFile))
                    cancelled = Features.Marketplace.MarketplaceStore.Cancel(who, id);

                int afterCancel = ItemCount(who, "Steel");
                bool stillListed = Features.Marketplace.MarketplaceStore.HasSellerListings(who);
                Features.Marketplace.MarketplaceStore.Cancel(who, id);
                TreasuryStore.PurgeOwnerForTest(who);
                // Refunding first would hand back 40 steel AND leave the listing on disk to sell again.
                return (!cancelled && stillListed && afterCancel == afterPost,
                    !cancelled && stillListed && afterCancel == afterPost
                        ? "refused, listing intact, nothing refunded twice"
                        : $"cancelled={cancelled}, stillListed={stillListed}, held {afterPost} -> {afterCancel}");
            });

            Check("Marketplace: a buy that cannot be saved charges nobody", () =>
            {
                string seller = "selftest_durability_s" + Guid.NewGuid().ToString("N").Substring(0, 6);
                string buyer  = "selftest_durability_b" + Guid.NewGuid().ToString("N").Substring(0, 6);
                if (!TreasuryStore.DepositItem(seller, "Steel", 100, "selftest seed")) return (false, "could not seed the seller");
                if (!TreasuryStore.DepositSilver(buyer, 5000, "selftest seed")) return (false, "could not seed the buyer");
                long id = Features.Marketplace.MarketplaceStore.Post(seller, "Steel", 40, 5, "public", 0, out _);
                if (id == 0) return (false, "could not seed a listing");
                long buyerBefore = TreasuryStore.GetPersonalSilver(buyer);

                bool bought;
                using (FailWrites(KmhDataPaths.MarketplaceFile))
                    bought = Features.Marketplace.MarketplaceStore.Buy(buyer, id, 10, out _, out _, out _);

                long buyerAfter = TreasuryStore.GetPersonalSilver(buyer);
                int  buyerGoods = ItemCount(buyer, "Steel");
                Features.Marketplace.MarketplaceStore.Cancel(seller, id);
                TreasuryStore.PurgeOwnerForTest(seller);
                TreasuryStore.PurgeOwnerForTest(buyer);
                // Unwritten, the reservation is undone by the restart and the same units sell a second time.
                return (!bought && buyerAfter == buyerBefore && buyerGoods == 0,
                    !bought && buyerAfter == buyerBefore && buyerGoods == 0
                        ? "refused before any silver or goods moved"
                        : $"bought={bought}, silver {buyerBefore} -> {buyerAfter}, goods={buyerGoods} - THIS DUPLICATES THE LISTING");
            });

            Check("Marketplace: a house-pool debit that cannot be saved is refused", () =>
            {
                long before = Features.Marketplace.MarketplaceStore.HousePoolBalance();
                Features.Marketplace.MarketplaceStore.TryCreditHousePool(500, "selftest seed");
                long seeded = Features.Marketplace.MarketplaceStore.HousePoolBalance();

                bool debited;
                using (FailWrites(KmhDataPaths.MarketplaceFile))
                    debited = Features.Marketplace.MarketplaceStore.TryDebitHousePool(200, "selftest debit");

                long after = Features.Marketplace.MarketplaceStore.HousePoolBalance();
                Features.Marketplace.MarketplaceStore.TryDebitHousePool(seeded - before, "selftest cleanup");
                return (!debited && after == seeded,
                    !debited && after == seeded ? "refused, pool intact"
                                                : $"debited={debited}, pool {seeded} -> {after}");
            });

            Check("Auctions: a post that cannot be saved returns the goods", () =>
            {
                string who = "selftest_durability_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (!TreasuryStore.DepositItem(who, "Steel", 60, "selftest seed")) return (false, "could not seed the vault");

                long id;
                using (FailWrites(KmhDataPaths.AuctionsFile))
                    (id, _) = Features.Auctions.AuctionStore.Post(who, "Steel", "", 0, 25, 100, 10, 0, 24, "public");

                int held = ItemCount(who, "Steel");
                bool active = Features.Auctions.AuctionStore.HasUserActivity(who);
                TreasuryStore.PurgeOwnerForTest(who);
                return (id == 0 && !active && held == 60,
                    id == 0 && !active && held == 60 ? "no auction, and all 60 steel are back"
                                                     : $"id={id}, active={active}, held={held}/60 - THIS DESTROYS THE SELLER'S GOODS");
            });

            Check("WantBoard: a post that cannot be saved refunds the escrow", () =>
            {
                string who = "selftest_durability_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (!TreasuryStore.DepositSilver(who, 4000, "selftest seed")) return (false, "could not seed the vault");
                long seeded = TreasuryStore.GetPersonalSilver(who);

                long id;
                using (FailWrites(KmhDataPaths.WantsFile))
                    (id, _) = Features.WantBoard.WantStore.Post(who, "Steel", 20, 10, 24, "public", 0, "", false, false, false);

                long after = TreasuryStore.GetPersonalSilver(who);
                bool open = Features.WantBoard.WantStore.HasBuyerWants(who);
                TreasuryStore.PurgeOwnerForTest(who);
                return (id == 0 && !open && after == seeded,
                    id == 0 && !open && after == seeded ? "no want, escrow returned in full"
                                                       : $"id={id}, open={open}, silver {seeded} -> {after} - THIS STRANDS THE BUYER'S ESCROW");
            });

            // Nothing may fill, bid on or save a new post between its insert and its own save, or a failed save's refund
            // pays out what a fill already took.
            Check("Boards: a new listing's, want's, auction's, quest's or letter's own save runs inside the store's lock", () =>
            {
                string who = "selftest_durability_" + Guid.NewGuid().ToString("N").Substring(0, 8), to = who + "_to";
                if (!TreasuryStore.DepositSilver(who, 4000, "selftest seed") || !TreasuryStore.DepositItem(who, "Steel", 60, "selftest seed"))
                    return (false, "could not seed the vault");
                object LockOf(Type t) => t.GetField("_lock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null);
                object wantLock = LockOf(typeof(Features.WantBoard.WantStore)), auctionLock = LockOf(typeof(Features.Auctions.AuctionStore)),
                       marketLock = LockOf(typeof(Features.Marketplace.MarketplaceStore)), questLock = LockOf(typeof(Features.Quests.QuestStore)),
                       mailLock = LockOf(typeof(Features.Mail.MailStore));
                bool wantHeld = false, auctionHeld = false, marketHeld = false, questHeld = false, mailHeld = false;
                long questId = -1, letterId = -1;
                try
                {
                    using (JsonFileStore.FailWritesForTest(p => { if (p == KmhDataPaths.WantsFile) wantHeld = System.Threading.Monitor.IsEntered(wantLock); return null; }))
                        Features.WantBoard.WantStore.Post(who, "Steel", 20, 10, 24, "public", 0, "", false, false, false);
                    using (JsonFileStore.FailWritesForTest(p => { if (p == KmhDataPaths.AuctionsFile) auctionHeld = System.Threading.Monitor.IsEntered(auctionLock); return null; }))
                        Features.Auctions.AuctionStore.Post(who, "Steel", "", 0, 25, 100, 10, 0, 24, "public");
                    using (JsonFileStore.FailWritesForTest(p => { if (p == KmhDataPaths.MarketplaceFile) marketHeld = System.Threading.Monitor.IsEntered(marketLock); return null; }))
                        Features.Marketplace.MarketplaceStore.Post(who, "Steel", 10, 10, "public", 0, out _);
                    using (JsonFileStore.FailWritesForTest(p => { if (p == KmhDataPaths.QuestsFile) questHeld = System.Threading.Monitor.IsEntered(questLock); return null; }))
                        questId = Features.Quests.QuestStore.Post(who, Features.Quests.Dto.QuestEntry.KindDeliverItem,
                            Features.Quests.Dto.QuestEntry.VisibilityPublic, "selftest quest", "probe", 100, "Steel", 5, 24);
                    using (JsonFileStore.FailWritesForTest(p => { if (p == KmhDataPaths.MailFile) mailHeld = System.Threading.Monitor.IsEntered(mailLock); return null; }))
                        letterId = Features.Mail.MailStore.Send(who, to, "s", "b", 100, null, null, out _, out _, out _);
                    bool ok = wantHeld && auctionHeld && marketHeld && questHeld && mailHeld && questId > 0 && letterId > 0;
                    return (ok, $"want save under its lock={wantHeld} auction={auctionHeld} listing={marketHeld} quest={questHeld} letter={mailHeld} "
                              + $"(quest #{questId}, letter #{letterId})");
                }
                finally
                {
                    Features.Quests.QuestStore.PurgePoster(who);
                    Features.Mail.MailStore.PurgeUser(who);
                    Features.Mail.MailStore.PurgeUser(to);
                    Features.WantBoard.WantStore.PurgeBuyer(who);
                    Features.Auctions.AuctionStore.PurgeUser(who);
                    Features.Marketplace.MarketplaceStore.AdminPurgeSeller(who, dryRun: false);
                    TreasuryStore.PurgeOwnerForTest(who);
                }
            });

            Check("Global: an identity that cannot be written is reported, not assumed saved", () =>
            {
                byte[] cfgWas   = ReadOrNull(KmhDataPaths.GlobalConfigFile);
                byte[] stateWas = ReadOrNull(KmhDataPaths.GlobalSetupFile);
                Features.Global.GlobalConfig prevCfg =
                    Features.Global.GlobalConfig.ApplyForTest(new Features.Global.GlobalConfig { RegisteredServerId = "selftest-srv" });
                Features.Global.GlobalSetupState prevState =
                    Features.Global.GlobalSetupState.ApplyForTest(new Features.Global.GlobalSetupState());
                try
                {
                    bool cfgOk = Features.Global.GlobalConfig.Current.Save();
                    bool stageOk = Features.Global.GlobalSetupState.Current_.Advance(Features.Global.SetupStage.Registered);

                    bool cfgFailed, stageFailed;
                    using (JsonFileStore.FailWritesForTest(p => p == KmhDataPaths.GlobalConfigFile
                                                             || p == KmhDataPaths.GlobalSetupFile ? "injected: disk full" : null))
                    {
                        cfgFailed   = !Features.Global.GlobalConfig.Current.Save();
                        stageFailed = !Features.Global.GlobalSetupState.Current_.Advance(Features.Global.SetupStage.Registered);
                    }
                    // A ServerId only in memory re-registers on restart, orphaning the identity Global already issued.
                    bool ok = cfgOk && stageOk && cfgFailed && stageFailed;
                    return (ok, ok ? "true when written, false when not"
                                   : $"written={cfgOk}/{stageOk}, refused={cfgFailed}/{stageFailed} - THIS RE-REGISTERS A NEW IDENTITY");
                }
                finally
                {
                    Features.Global.GlobalConfig.ApplyForTest(prevCfg);
                    Features.Global.GlobalSetupState.ApplyForTest(prevState);
                    RestoreOrDelete(KmhDataPaths.GlobalConfigFile, cfgWas);
                    RestoreOrDelete(KmhDataPaths.GlobalSetupFile, stateWas);
                }
            });

            Check("Quests: a post that cannot be saved returns the bounty", () =>
            {
                string who = "selftest_durability_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (!TreasuryStore.DepositSilver(who, 3000, "selftest seed")) return (false, "could not seed the vault");
                long seeded = TreasuryStore.GetPersonalSilver(who);

                long id;
                using (FailWrites(KmhDataPaths.QuestsFile))
                    id = Features.Quests.QuestStore.Post(who, Features.Quests.Dto.QuestEntry.KindDeliverItem,
                                                         Features.Quests.Dto.QuestEntry.VisibilityPublic,
                                                         "selftest quest", "probe", 500, "Steel", 5, 24);

                long after = TreasuryStore.GetPersonalSilver(who);
                TreasuryStore.PurgeOwnerForTest(who);
                return (id == 0 && after == seeded,
                    id == 0 && after == seeded ? "no quest, bounty returned in full"
                                               : $"id={id}, silver {seeded} -> {after} - THIS STRANDS THE POSTER'S BOUNTY");
            });

            Check("Guilds: authority the disk refused is not acknowledged", () =>
            {
                string owner = "selftest_g_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string mate  = "selftest_g_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string gname = "selftest_guild_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                if (!Features.Guilds.GuildStore.CreateGuildAndJoinAsAdmin(owner, gname, out string why)) return (false, "seed failed: " + why);
                if (!Features.Guilds.GuildStore.AddMember(mate, gname)) return (false, "could not seed a member");

                bool kicked;
                using (FailWrites(KmhDataPaths.GuildsFile))
                    kicked = Features.Guilds.GuildStore.Kick(owner, mate);

                // Told they were kicked while the disk still says otherwise is an authority rollback on restart.
                bool stillMember = string.Equals(Features.Guilds.GuildStore.CurrentGuildOf(mate), gname, StringComparison.OrdinalIgnoreCase);
                Features.Guilds.GuildStore.Kick(owner, mate);
                Features.Guilds.GuildStore.Leave(owner, out _);
                bool ok = !kicked && stillMember;
                return (ok, ok ? "refused, membership intact in memory and on disk"
                              : $"kicked={kicked}, stillMember={stillMember} - MEMORY AND DISK DISAGREE ON WHO IS IN THE GUILD");
            });

            Check("Guilds: settings and invites the disk refused are not acknowledged either", () =>
            {
                string owner = "selftest_g_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string target = "selftest_g_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string gname = "selftest_guild_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                if (!Features.Guilds.GuildStore.CreateGuildAndJoinAsAdmin(owner, gname, out string why)) return (false, "seed failed: " + why);
                if (!Features.Guilds.GuildStore.SetMotd(owner, "before")) return (false, "could not seed a motd");

                bool motdOk, joinOk, invited;
                using (FailWrites(KmhDataPaths.GuildsFile))
                {
                    motdOk  = Features.Guilds.GuildStore.SetMotd(owner, "after");
                    joinOk  = Features.Guilds.GuildStore.SetOpenJoin(owner, true, out _);
                    invited = Features.Guilds.GuildStore.Invite(owner, target, out _, out _);
                }
                // Rolled back too, or memory would keep serving a setting the disk will lose on restart.
                var g = Features.Guilds.GuildStore.BuildEnvelopeFor(owner).Guild;
                bool motdKept   = g != null && g.Motd == "before";
                bool joinKept   = g != null && !g.OpenJoin;
                bool noInvite   = g != null && (g.PendingInvites == null || !g.PendingInvites.Contains(target));
                Features.Guilds.GuildStore.Leave(owner, out _);
                bool ok = !motdOk && !joinOk && !invited && motdKept && joinKept && noInvite;
                return (ok, ok ? "all three refused and rolled back"
                              : $"motd={motdOk}/{motdKept}, openJoin={joinOk}/{joinKept}, invite={invited}/{noInvite}");
            });

            Check("Guilds: a perk bought while the buyer's authority moved is refunded, not applied", () =>
            {
                string owner = "selftest_g_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string gname = "selftest_guild_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                if (!Features.Guilds.GuildStore.CreateGuildAndJoinAsAdmin(owner, gname, out string why)) return (false, "seed failed: " + why);
                if (!TreasuryStore.DepositGuildSilver(gname, 50000, owner, "selftest seed")) return (false, "seed vault");
                long vaultBefore = TreasuryStore.GetGuildSilver(gname);

                // The vault charge inside BuyPerk raises this, landing in the window where the buyer's rank is no longer held.
                bool fired = false;
                Action<KMH.Sdk.Server.Events.TreasuryChangedEvent> moveAuthority = _ =>
                {
                    if (fired) return;
                    fired = true;
                    Features.Guilds.GuildStore.SetMotd(owner, "authority moved mid-purchase");
                };
                Extensibility.KmhEventBus.Instance.TreasuryChanged += moveAuthority;
                bool bought;
                int lvl, cost;
                string reason;
                try { bought = Features.Guilds.GuildStore.BuyPerk(owner, "marketplace_tax_cut", out reason, out lvl, out cost); }
                finally { Extensibility.KmhEventBus.Instance.TreasuryChanged -= moveAuthority; }

                bool notApplied = Features.Guilds.GuildStore.GetMarketplaceTaxReductionPoints(gname) == 0;
                bool refunded   = TreasuryStore.GetGuildSilver(gname) == vaultBefore;
                Features.Guilds.GuildStore.Leave(owner, out _);
                TreasuryStore.PurgeOwnerForTest(gname);
                bool ok = fired && !bought && notApplied && refunded;
                return (ok, ok ? "authority moved mid-charge: perk refused and the vault refunded in full"
                              : $"interleaved={fired}, bought={bought} ({reason}), notApplied={notApplied}, refunded={refunded}");
            });

            Check("Invalidation: a commit nobody announced is still pushed on the next tick", () =>
            {
                string seller = "selftest_inv_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (!TreasuryStore.DepositItem(seller, "Steel", 2, "selftest seed")) return (false, "seed");
                Features.Marketplace.MarketplaceHandler.BroadcastSnapshot();
                bool clean = !KmhInvalidation.MarketplacePending;

                // A store path that commits without announcing leaves the mark standing.
                if (!Features.Marketplace.MarketplaceStore.SaveToDisk()) return (false, "could not commit");
                bool marked = KmhInvalidation.MarketplacePending;

                KmhInvalidation.Drain();
                bool drained = !KmhInvalidation.MarketplacePending;
                TreasuryStore.PurgeOwnerForTest(seller);
                bool ok = clean && marked && drained;
                return (ok, ok ? "commit marked the area, the drain pushed and cleared it"
                              : $"cleanAfterBroadcast={clean}, markedByCommit={marked}, clearedByDrain={drained}");
            });

            Check("Recovery: a hold that cannot be written is not reported as safe", () =>
            {
                string who = "selftest_durability_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                long id;
                bool queuedForRetry, knownMemoryOnly;
                // Read inside the scope: disposing the seam clears the failure state it recorded.
                using (FailWrites(KmhDataPaths.RecoveryFile))
                {
                    id = Features.Recovery.RecoveryStore.HoldSilver(who, 700, "selftest", "probe");
                    queuedForRetry  = ExpirySweeper.ShouldRetrySaves;
                    knownMemoryOnly = Features.Recovery.RecoveryStore.MemoryOnlyHoldCount == 1;
                }

                // The record still exists to be retried; what must not happen is calling it safe on disk.
                bool inMemory   = Features.Recovery.RecoveryStore.ForUser(who).Count == 1;
                bool durableNow = Features.Recovery.RecoveryStore.SaveToDisk();
                bool clearedAfterWrite = Features.Recovery.RecoveryStore.MemoryOnlyHoldCount == 0;
                Features.Recovery.RecoveryStore.ClearUser(who);
                bool ok = id != 0 && inMemory && queuedForRetry && knownMemoryOnly && durableNow && clearedAfterWrite;
                return (ok, ok
                    ? "held, known memory-only, retry armed, durable once writable"
                    : $"id={id}, inMemory={inMemory}, retryArmed={queuedForRetry}, memoryOnly={knownMemoryOnly}, durable={durableNow}, cleared={clearedAfterWrite}");
            });

            Check("Persistence: a status export that keeps failing never freezes the economy; a real store still does", () =>
            {
                JsonFileStore.ClearFailureStateForTest();
                try
                {
                    bool statusFrozen, storeFrozen;
                    using (FailWrites(KmhDataPaths.StatusFile))
                    {
                        for (int i = 0; i < 4; i++) Maintenance.KmhStatusExport.WriteToDisk();
                        statusFrozen = JsonFileStore.AnyStoreUnwritable;
                    }
                    using (FailWrites(KmhDataPaths.RecoveryFile))
                    {
                        for (int i = 0; i < 4; i++) Features.Recovery.RecoveryStore.SaveToDisk();
                        storeFrozen = JsonFileStore.AnyStoreUnwritable;
                    }
                    bool ok = !statusFrozen && storeFrozen;
                    return (ok, $"statusFrozen={statusFrozen} storeFrozen={storeFrozen}");
                }
                finally { JsonFileStore.ClearFailureStateForTest(); Features.Recovery.RecoveryStore.SaveToDisk(); }
            });

            Check("Persistence: one failed save is retried, not only three", () =>
            {
                JsonFileStore.ClearFailureStateForTest();
                bool quietWhenClean = !ExpirySweeper.ShouldRetrySaves;
                bool retryArmed, notFrozenYet;
                using (FailWrites(KmhDataPaths.RecoveryFile))
                {
                    Features.Recovery.RecoveryStore.SaveToDisk();
                    // The freeze deliberately still waits for a repeated failure; the retry sweeper must not.
                    retryArmed   = ExpirySweeper.ShouldRetrySaves;
                    notFrozenYet = !JsonFileStore.AnyStoreUnwritable;
                }
                bool ok = quietWhenClean && retryArmed && notFrozenYet;
                return (ok, ok
                    ? "first failure arms the retry without freezing the economy"
                    : $"clean={quietWhenClean}, retryArmed={retryArmed}, notFrozenYet={notFrozenYet}");
            });

            // I-146: every retry rewrites every store, so a store that keeps failing is retried less often, never less than every 5 minutes.
            Check("Persistence: a store that keeps failing is retried with a back-off to 5 minutes, and a fresh failure at once", () =>
            {
                JsonFileStore.ClearFailureStateForTest();
                ExpirySweeper.RetryIfDue(0, () => 0);
                var at = new List<int>();
                bool freshAtOnce;
                long t0 = DateTime.UtcNow.Ticks, minute = TimeSpan.FromMinutes(1).Ticks;
                try
                {
                    using (FailWrites(KmhDataPaths.RecoveryFile))
                    {
                        Features.Recovery.RecoveryStore.SaveToDisk();
                        for (int m = 0; m <= 20; m++)
                            ExpirySweeper.RetryIfDue(t0 + m * minute, () => { at.Add(m); return 0; });
                    }
                    JsonFileStore.ClearFailureStateForTest();
                    ExpirySweeper.RetryIfDue(t0 + 21 * minute, () => 0);
                    using (FailWrites(KmhDataPaths.RecoveryFile))
                    {
                        Features.Recovery.RecoveryStore.SaveToDisk();
                        freshAtOnce = ExpirySweeper.RetryIfDue(t0 + 22 * minute, () => 0);
                    }
                }
                finally
                {
                    JsonFileStore.ClearFailureStateForTest();
                    ExpirySweeper.RetryIfDue(0, () => 0);
                    Features.Recovery.RecoveryStore.SaveToDisk();
                }
                string got = string.Join(",", at);
                bool ok = got == "0,1,3,7,12,17" && freshAtOnce;
                return (ok, $"retried at minutes {got} (want 0,1,3,7,12,17) fresh failure retried at once={freshAtOnce}");
            });

            Check("Persistence: a player report that cannot be saved neither freezes the economy nor arms the store retry", () =>
            {
                JsonFileStore.ClearFailureStateForTest();
                string report = System.IO.Path.Combine(KmhDataPaths.ReportsDir, "selftest" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".json");
                bool frozen, retryArmed;
                using (FailWrites(report))
                {
                    for (int i = 0; i < 4; i++) JsonFileStore.Save(report, new Dictionary<string, int> { ["n"] = i });
                    frozen = JsonFileStore.AnyStoreUnwritable;
                    retryArmed = ExpirySweeper.ShouldRetrySaves;
                }
                return (!frozen && !retryArmed, $"frozen={frozen} retryArmed={retryArmed}");
            });

            // Staff status, support bundles and a held deposit's close all read these, so an advisory file must not count.
            Check("Persistence: a status file that keeps failing is not reported as an unsaved or unwritable store; a real store still is", () =>
            {
                JsonFileStore.ClearFailureStateForTest();
                try
                {
                    bool statusUnsaved, storeUnsaved;
                    string statusHealth, storeHealth;
                    using (FailWrites(KmhDataPaths.StatusFile))
                    {
                        for (int i = 0; i < 4; i++) Maintenance.KmhStatusExport.WriteToDisk();
                        statusUnsaved = JsonFileStore.AnyStoreUnsaved;
                        statusHealth = JsonFileStore.DescribeHealth();
                    }
                    using (FailWrites(KmhDataPaths.RecoveryFile))
                    {
                        Features.Recovery.RecoveryStore.SaveToDisk();
                        storeUnsaved = JsonFileStore.AnyStoreUnsaved;
                        storeHealth = JsonFileStore.DescribeHealth();
                    }
                    bool statusQuiet = !statusUnsaved && statusHealth.StartsWith("Persistence: all stores written", StringComparison.Ordinal)
                                    && statusHealth.Contains("1 status/report/extension");
                    bool storeCounted = storeUnsaved && storeHealth.Contains("1 unsaved/retrying");
                    return (statusQuiet && storeCounted, $"status: unsaved={statusUnsaved} '{statusHealth}'; store: unsaved={storeUnsaved} '{storeHealth}'");
                }
                finally { JsonFileStore.ClearFailureStateForTest(); Features.Recovery.RecoveryStore.SaveToDisk(); }
            });

            Check("Recovery: held guild sale tax goes to the guild or back to its seller, never a personal vault of the guild's name", () =>
            {
                string seller = "selftest_gtax_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string guild = "SelftestGoneGuild" + Guid.NewGuid().ToString("N").Substring(0, 6);
                string live = "selftest_gtaxg_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string founder = "selftest_gtaxf_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                try
                {
                    long id = Features.Recovery.RecoveryStore.HoldGuildTax(seller, guild, 40, "selftest sale");
                    long sellerBefore = TreasuryStore.GetPersonalSilver(seller);
                    bool retried = Features.Recovery.RecoveryStore.Retry(id, out string msg);
                    bool toSeller = TreasuryStore.GetPersonalSilver(seller) == sellerBefore + 40;
                    bool noPhantom = TreasuryStore.GetPersonalSilver(guild) == 0;

                    long legacy = Features.Recovery.RecoveryStore.HoldSilver(guild, 30, "selftest sale", Features.Recovery.RecoveryStore.GuildTaxReason);
                    bool legacyRetry = Features.Recovery.RecoveryStore.Retry(legacy, out _);
                    bool legacyRefund = Features.Recovery.RecoveryStore.RefundAsSilver(legacy, out _);
                    bool legacyHeld = Features.Recovery.RecoveryStore.ForUser(guild).Count == 1 && TreasuryStore.GetPersonalSilver(guild) == 0;

                    bool founded = Features.Guilds.GuildStore.CreateGuildAndJoinAsAdmin(founder, live, out _);
                    long liveHold = Features.Recovery.RecoveryStore.HoldGuildTax(seller, live, 25, "selftest sale");
                    long sellerBeforeLive = TreasuryStore.GetPersonalSilver(seller);
                    bool liveRetried = Features.Recovery.RecoveryStore.Retry(liveHold, out _);
                    bool toGuild = founded && TreasuryStore.GetGuildSilver(live) == 25 && TreasuryStore.GetPersonalSilver(seller) == sellerBeforeLive;

                    // Held for an earlier guild of that name: the guild that took the name since is not paid.
                    long staleHold = Features.Recovery.RecoveryStore.HoldGuildTax(seller, live, 20, "selftest sale", "an-earlier-incarnation");
                    long sellerBeforeStale = TreasuryStore.GetPersonalSilver(seller);
                    bool staleRetried = Features.Recovery.RecoveryStore.Retry(staleHold, out _);
                    bool staleToSeller = staleRetried && TreasuryStore.GetGuildSilver(live) == 25 && TreasuryStore.GetPersonalSilver(seller) == sellerBeforeStale + 20;

                    long noGuild = Features.Recovery.RecoveryStore.HoldGuildTax(seller, "", 15, "selftest sale");
                    long sellerBeforeNone = TreasuryStore.GetPersonalSilver(seller);
                    bool noGuildPaid = Features.Recovery.RecoveryStore.Retry(noGuild, out _) && TreasuryStore.GetPersonalSilver(seller) == sellerBeforeNone + 15;
                    bool ok = id > 0 && retried && toSeller && noPhantom && !legacyRetry && !legacyRefund && legacyHeld && liveRetried && toGuild && staleToSeller && noGuildPaid;
                    return (ok, $"retried={retried} ({msg}) toSeller={toSeller} noPhantom={noPhantom} legacyRefused={!legacyRetry && !legacyRefund} "
                              + $"legacyHeld={legacyHeld} liveGuildPaid={toGuild} (vault {TreasuryStore.GetGuildSilver(live)}) earlierGuildsTaxToSeller={staleToSeller} noGuildToSeller={noGuildPaid}");
                }
                finally
                {
                    Features.Guilds.GuildStore.Leave(founder, out _);
                    Features.Recovery.RecoveryStore.ClearUser(seller); Features.Recovery.RecoveryStore.ClearUser(guild);
                    TreasuryStore.PurgeOwnerForTest(seller); TreasuryStore.PurgeOwnerForTest(guild);
                    TreasuryStore.PurgeOwnerForTest(founder); TreasuryStore.PurgeOwnerForTest(live);
                }
            });

            Check("Recovery: house tax a sale could not credit is held for the house pool and retried there, never paid to the seller (T-D11)", () =>
            {
                string seller = "selftest_htax_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                long poolBefore = Features.Marketplace.MarketplaceStore.HousePoolBalance();
                long sellerBefore = TreasuryStore.GetPersonalSilver(seller);
                bool retried = false;
                try
                {
                    var split = new Features.Economy.SaleSplit { BuyerCharge = 100, SellerPayout = 80, ServerTax = 20, Seller = seller };
                    Features.Economy.SaleSplit.Unsettled left;
                    using (FailWrites(KmhDataPaths.MarketplaceFile))
                        left = split.Settle(seller, "selftest sale", "selftest-htax-" + seller);
                    List<Features.Recovery.Dto.RecoveryRecord> held = Features.Recovery.RecoveryStore.ForUser(seller);
                    long id = held.Count == 1 ? held[0].Id : 0;
                    bool forPool = left.ToHousePool == 20 && id > 0 && Features.Recovery.RecoveryStore.IsHouseTax(held[0])
                                && Features.Recovery.RecoveryStore.Describe(held[0]).Contains("house pool");
                    bool refundRefused = id > 0 && !Features.Recovery.RecoveryStore.RefundAsSilver(id, out _);
                    string msg = "";
                    retried = id > 0 && Features.Recovery.RecoveryStore.Retry(id, out msg);
                    bool toPool = Features.Marketplace.MarketplaceStore.HousePoolBalance() == poolBefore + 20
                               && TreasuryStore.GetPersonalSilver(seller) == sellerBefore;
                    // A cleanup of the seller clears their holds, but house tax still reaches the pool first.
                    long cleanupHold = Features.Recovery.RecoveryStore.HoldSilver(seller, 7, "selftest sale 2", Features.Recovery.RecoveryStore.HouseTaxReason);
                    long poolBeforeCleanup = Features.Marketplace.MarketplaceStore.HousePoolBalance();
                    KmhPlayerCleanup.ClearRecovery(seller, true, _ => { });
                    bool cleanupToPool = cleanupHold > 0 && Features.Marketplace.MarketplaceStore.HousePoolBalance() == poolBeforeCleanup + 7
                                      && Features.Recovery.RecoveryStore.ForUser(seller).Count == 0;
                    if (cleanupToPool) Features.Marketplace.MarketplaceStore.TryDebitHousePoolOnce("selftest-htax-clean-" + seller, 7, "selftest");
                    bool ok = forPool && refundRefused && retried && toPool && cleanupToPool;
                    return (ok, $"heldForPool={forPool} refundRefused={refundRefused} retried={retried} ({msg}) cleanupToPool={cleanupToPool} "
                              + $"pool {poolBefore}->{Features.Marketplace.MarketplaceStore.HousePoolBalance()} seller {sellerBefore}->{TreasuryStore.GetPersonalSilver(seller)}");
                }
                finally
                {
                    if (retried) Features.Marketplace.MarketplaceStore.TryDebitHousePoolOnce("selftest-htax-back-" + seller, 20, "selftest");
                    Features.Recovery.RecoveryStore.ClearUser(seller);
                    TreasuryStore.PurgeOwnerForTest(seller);
                }
            });

            // Named after the seller, an unreachable house or guild tax reads as theirs, and 'drop' would pay it to them.
            Check("Recovery: a failed retry of held sale tax names the house pool or guild it could not reach, not the seller", () =>
            {
                string tag = Guid.NewGuid().ToString("N").Substring(0, 8);
                string seller = "selftest_rtax_" + tag, founder = "selftest_rtaxf_" + tag, guild = "selftest_rtaxg_" + tag;
                try
                {
                    bool founded = Features.Guilds.GuildStore.CreateGuildAndJoinAsAdmin(founder, guild, out _)
                                && TreasuryStore.DepositGuildSilver(guild, 1, founder, "selftest seed");
                    long house = Features.Recovery.RecoveryStore.HoldSilver(seller, 11, "selftest sale", Features.Recovery.RecoveryStore.HouseTaxReason);
                    long gtax = Features.Recovery.RecoveryStore.HoldGuildTax(seller, guild, 12, "selftest sale");
                    bool housePaid, guildPaid;
                    string houseMsg, guildMsg;
                    using (FailWrites(KmhDataPaths.MarketplaceFile))
                        housePaid = Features.Recovery.RecoveryStore.Retry(house, out houseMsg);
                    string guildFile = TreasuryVaultFiles.FileFor(guild);
                    using (JsonFileStore.FailWritesForTest(p => p.EndsWith(guildFile, StringComparison.OrdinalIgnoreCase) ? "injected: disk full" : null))
                        guildPaid = Features.Recovery.RecoveryStore.Retry(gtax, out guildMsg);
                    bool houseNamed = !housePaid && houseMsg.Contains("house pool") && !houseMsg.Contains(seller);
                    bool guildNamed = !guildPaid && guildMsg.Contains($"guild '{guild}'") && !guildMsg.Contains("can't reach");
                    bool stillHeld = Features.Recovery.RecoveryStore.ForUser(seller).Count == 2;
                    bool ok = founded && houseNamed && guildNamed && stillHeld;
                    return (ok, $"founded={founded} house: '{houseMsg}' guild: '{guildMsg}' stillHeld={stillHeld}");
                }
                finally
                {
                    Features.Guilds.GuildStore.Leave(founder, out _);
                    Features.Recovery.RecoveryStore.ClearUser(seller);
                    TreasuryStore.PurgeOwnerForTest(seller); TreasuryStore.PurgeOwnerForTest(founder); TreasuryStore.PurgeOwnerForTest(guild);
                }
            });

            Check("Recovery: a seller's cleanup pays their held guild sale tax to the guild, and keeps sale tax it cannot pay yet", () =>
            {
                string tag = Guid.NewGuid().ToString("N").Substring(0, 8);
                string seller = "selftest_ctax_" + tag, founder = "selftest_ctaxf_" + tag, guild = "selftest_ctaxg_" + tag;
                try
                {
                    bool founded = Features.Guilds.GuildStore.CreateGuildAndJoinAsAdmin(founder, guild, out _);
                    Features.Recovery.RecoveryStore.HoldGuildTax(seller, guild, 25, "selftest sale");
                    long house = Features.Recovery.RecoveryStore.HoldSilver(seller, 9, "selftest sale", Features.Recovery.RecoveryStore.HouseTaxReason);
                    using (FailWrites(KmhDataPaths.MarketplaceFile))
                        KmhPlayerCleanup.ClearRecovery(seller, true, _ => { });
                    List<Features.Recovery.Dto.RecoveryRecord> left = Features.Recovery.RecoveryStore.ForUser(seller);
                    bool ok = founded && TreasuryStore.GetGuildSilver(guild) == 25 && left.Count == 1 && left[0].Id == house;
                    return (ok, $"guild vault {TreasuryStore.GetGuildSilver(guild)} of 25; held after cleanup: {left.Count} (expected only the unpaid house tax)");
                }
                finally
                {
                    Features.Guilds.GuildStore.Leave(founder, out _);
                    Features.Recovery.RecoveryStore.ClearUser(seller);
                    TreasuryStore.PurgeOwnerForTest(seller); TreasuryStore.PurgeOwnerForTest(founder); TreasuryStore.PurgeOwnerForTest(guild);
                }
            });

            Check("Recovery: a triage that cannot be recorded delivers nothing", () =>
            {
                string who = "selftest_durability_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                long id = Features.Recovery.RecoveryStore.HoldSilver(who, 250, "selftest", "probe");
                if (id == 0) return (false, "could not seed a held record");
                long before = TreasuryStore.GetPersonalSilver(who);

                bool retried;
                using (FailWrites(KmhDataPaths.RecoveryFile))
                    retried = Features.Recovery.RecoveryStore.Retry(id, out _);

                long after = TreasuryStore.GetPersonalSilver(who);
                bool stillHeld = Features.Recovery.RecoveryStore.ForUser(who).Count == 1;
                Features.Recovery.RecoveryStore.ClearUser(who);
                TreasuryStore.PurgeOwnerForTest(who);
                // Delivering first and recording after is what lets one held record pay out twice across a restart.
                return (!retried && after == before && stillHeld,
                    !retried && after == before && stillHeld
                        ? "refused, record still held, nothing paid"
                        : $"retried={retried}, silver {before} -> {after}, stillHeld={stillHeld} - THIS CAN PAY THE SAME RECORD TWICE");
            });

            Check("Treasury: repeated failures raise the degraded gate", () =>
            {
                string who = "selftest_durability_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                if (!TreasuryStore.DepositSilver(who, 1000, "selftest seed")) return (false, "could not seed the vault");
                bool degradedDuring;
                using (FailWrites(KmhDataPaths.TreasuryFile))
                {
                    for (int i = 0; i < 3; i++) TreasuryStore.WithdrawSilver(who, 10, "selftest");
                    degradedDuring = KmhMaintenanceGate.PersistenceDegraded;
                }
                bool clearedAfter = !KmhMaintenanceGate.PersistenceDegraded;
                TreasuryStore.PurgeOwnerForTest(who);
                // Per-transaction refusal is the guard; the global freeze is only the owner-facing safety net on top.
                return (degradedDuring && clearedAfter,
                    $"degraded during={degradedDuring}, cleared after={clearedAfter}");
            });

            // A store changed mid-write must count its skipped save, or nothing retries it and its freeze lasts until restart.
            Check("Persistence: a store that changes while being written is retried, and the freeze it raised clears", () =>
            {
                JsonFileStore.ClearFailureStateForTest();
                string path = ScratchFile;
                byte[] was = ReadOrNull(path);
                try
                {
                    bool failed = !JsonFileStore.Save(path, new ChangingProbe());
                    bool retryArmed = ExpirySweeper.ShouldRetrySaves;
                    KmhMaintenanceGate.SetPersistenceDegraded(true);   // what the ledger does when its save fails
                    bool saved = JsonFileStore.Save(path, new Dictionary<string, int> { { "ok", 1 } });
                    bool cleared = !ExpirySweeper.ShouldRetrySaves && !KmhMaintenanceGate.PersistenceDegraded;
                    bool ok = failed && retryArmed && saved && cleared;
                    return (ok, ok ? "counted, retried, and the next good save lifts the freeze"
                                  : $"failed={failed}, retryArmed={retryArmed}, saved={saved}, freezeCleared={cleared}"
                                    + (!cleared ? " - VALUE MOVES STAY FROZEN UNTIL A RESTART" : ""));
                }
                finally { RestoreOrDelete(path, was); JsonFileStore.ClearFailureStateForTest(); }
            });

            Check("Transactions: a row changing while the ledger is copied is copied again, not a failed save", () =>
            {
                string who = "selftest_durability_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                int copies = 0;
                Transactions.KmhTransactionRepository.BeforeSnapshotForTest = () =>
                {
                    if (copies++ == 0) throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
                };
                Transactions.KmhTransaction tx = Transactions.KmhTransaction.Create(who, "selftest", Transactions.KmhTxType.Withdrawal, "selftest");
                bool added;
                try { added = Transactions.KmhTransactionRepository.Add(tx); }
                finally { Transactions.KmhTransactionRepository.BeforeSnapshotForTest = null; }
                if (added) Transactions.KmhTransactionRepository.Abort(tx);
                bool frozen = KmhMaintenanceGate.PersistenceDegraded;
                bool ok = added && copies >= 2 && !frozen;
                return (ok, ok ? "copied again and saved"
                              : $"added={added}, copies={copies}, frozen={frozen}");
            });

            return r;
        }

        // Serializes the way a collection changed mid-write does.
        private sealed class ChangingProbe
        {
            public IEnumerable<int> Rows => Changing();
            private static IEnumerable<int> Changing()
            {
                yield return 1;
                throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
            }
        }
    }
}
