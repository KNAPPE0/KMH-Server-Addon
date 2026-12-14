using System;
using System.Collections.Generic;
using System.IO;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Maintenance
{
    // Driven against real folders: the backup and restore failures that matter are filesystem ones.
    internal static class KmhBackupSelfTest
    {
        private static string Scratch(string name)
            => Path.Combine(Path.GetTempPath(), "kmh-backup-selftest", name + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));

        // A local account's form that no machine has; an access entry may name it.
        private const string TestOwnerSid = "S-1-5-21-1000000001-2000000002-3000000003-1001";

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static (bool Protected, List<string> Rules) Rules(string path)
        {
            var acl = new FileInfo(path).GetAccessControl();
            var list = new List<string>();
            foreach (System.Security.AccessControl.FileSystemAccessRule r in acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)))
                list.Add($"{r.IdentityReference.Value}:{r.FileSystemRights}");
            return (acl.AreAccessRulesProtected, list);
        }

        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            // The offline runner boots nothing, so without this the checks resolve KMH-Data against the launch folder.
            KmhDataPaths.EnsureFolder();
            if (!File.Exists(KmhDataPaths.TreasuryMetaFile)) File.WriteAllText(KmhDataPaths.TreasuryMetaFile, "{}");

            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe) => Diagnostics.KmhSelfTestResult.Check(r, name, probe);

            // I-176: a package or backup path never names a drive or stream, and no write lands outside the folder.
            Check("Setup: a package path with a drive or stream colon is refused, and no extract escapes its folder", () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "kmh-inside-" + Guid.NewGuid().ToString("N").Substring(0, 6));
                bool colons = !Setup.SetupBackup.SafeRelative("C:evil.dll") && !Setup.SetupBackup.SafeRelative("KMH-Data/x.json:stream")
                           && Setup.SetupBackup.SafeRelative("KMH-Data/Config/Mods.json");
                bool escape;
                try { Setup.SetupBackup.Inside(root, "../outside.dll"); escape = true; } catch (Setup.SetupAbort) { escape = false; }
                bool inside = Setup.SetupBackup.Inside(root, "Tools/ffmpeg").StartsWith(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase);
                return (colons && !escape && inside, $"colons refused={colons} escape refused={!escape} inside kept={inside}");
            });

            Check("Backup: a setup backup leaves out the media cache, debug logs and snapshots, and a setup restore carries them across", () =>
            {
                string dir = Scratch("setup-zip");
                try
                {
                    void Put(string rel, string text) { string f = Path.Combine(dir, rel); Directory.CreateDirectory(Path.GetDirectoryName(f)); File.WriteAllText(f, text); }
                    Put("KMH-Data/Players/a.json", "{}"); Put("KMH-Data/MediaCache/v.mp4", "x"); Put("KMH-Data/Debug/d.log", "x");
                    Put("KMH-Data/Snapshots/s.json", "new"); Put("Configs/c.json", "{}");
                    string zip;
                    using (var io = new Setup.SetupIo(Newtonsoft.Json.Linq.JObject.Parse("{}"), true))
                        zip = Setup.SetupBackup.Backup(dir, io, "selftest", new Dictionary<string, string>());
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    using (var z = System.IO.Compression.ZipFile.OpenRead(zip)) foreach (var e in z.Entries) names.Add(e.FullName);
                    bool lean = names.Contains("KMH-Data/Players/a.json") && names.Contains("Configs/c.json")
                             && !names.Contains("KMH-Data/MediaCache/v.mp4") && !names.Contains("KMH-Data/Debug/d.log") && !names.Contains("KMH-Data/Snapshots/s.json");
                    // As after a restore: the moved-aside data holds the archive, the restored data an older copy of one file.
                    string parked = Path.Combine(dir, "parked");
                    Put("parked/KMH-Data/Snapshots/s.json", "moved"); Put("parked/KMH-Data/Snapshots/t.json", "moved"); Put("parked/KMH-Data/Players/a.json", "aside");
                    File.WriteAllText(Path.Combine(dir, "KMH-Data", "Snapshots", "s.json"), "restored");
                    Setup.SetupBackup.CarryExcluded(dir, parked, null);
                    bool carried = File.ReadAllText(Path.Combine(dir, "KMH-Data", "Snapshots", "s.json")) == "restored"
                                && File.ReadAllText(Path.Combine(dir, "KMH-Data", "Snapshots", "t.json")) == "moved"
                                && File.ReadAllText(Path.Combine(dir, "KMH-Data", "Players", "a.json")) == "{}";
                    bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Setup.SetupBackup", "RestoreData").Contains("CarryExcluded");
                    return (lean && carried && wired, $"zip leaves them out {lean} ({names.Count} entries), restore carries the archive and overwrites nothing {carried}, restore wired {wired}");
                }
                finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
            });

            Check("Backup: while a backup reads a file, a store can still replace it and a log can still append to it", () =>
            {
                string dir = Scratch("share");
                try
                {
                    Directory.CreateDirectory(dir);
                    string f = Path.Combine(dir, "store.json"), log = Path.Combine(dir, "h.jsonl");
                    File.WriteAllText(f, "old"); File.WriteAllText(log, "a\n");
                    string replaced = "no", appended = "no", read = "";
                    using (FileStream s = KmhDataBackup.OpenForCopy(f))
                    using (FileStream l = KmhDataBackup.OpenForCopy(log))
                    {
                        // The store's own save, not a bare File.Move: Windows refuses the plain rename while the copy reads.
                        try { replaced = JsonFileStore.SaveText(f, "new", JsonFileStore.NextSequence()) ? "yes" : "save failed"; }
                        catch (Exception ex) { replaced = ex.GetType().Name; }
                        if (replaced != "yes") JsonFileStore.ClearFailureStateForTest();
                        try { File.AppendAllText(log, "b\n"); appended = "yes"; } catch (Exception ex) { appended = ex.GetType().Name; }
                        using (var rd = new StreamReader(s)) read = rd.ReadToEnd();
                    }
                    // The copy is a local function inside a closure, so every method of the type is read.
                    bool wired = false;
                    var types = new List<Type> { typeof(KmhDataBackup) };
                    for (int i = 0; i < types.Count && i < 64; i++)
                        types.AddRange(types[i].GetNestedTypes(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic));
                    foreach (Type t in types)
                        foreach (System.Reflection.MethodInfo m in t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                                     | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly))
                            if (m.Name != "OpenForCopy")
                                foreach (System.Reflection.MethodBase c in KmhIlReader.Targets(m)) if (c.Name == "OpenForCopy") wired = true;
                    bool ok = replaced == "yes" && appended == "yes" && read == "old" && File.ReadAllText(f) == "new" && wired;
                    return (ok, $"replace during read: {replaced}, append: {appended}, copy read '{read}', live now '{File.ReadAllText(f)}', backup uses it {wired}");
                }
                finally { try { Directory.Delete(dir, true); } catch (Exception) { } JsonFileStore.ForgetDeleted(Path.Combine(dir, "store.json")); }
            });

            Check("Backup: day-old backup name claims are swept, a fresh one stays, and every reservation sweeps", () =>
            {
                string dir = Scratch("claims");
                try
                {
                    Directory.CreateDirectory(dir);
                    string old = Path.Combine(dir, "20000101-000000-old"), fresh = Path.Combine(dir, "20000101-000001-fresh");
                    File.WriteAllText(old, ""); File.WriteAllText(fresh, "");
                    File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
                    int n = KmhDataBackup.PruneClaims(dir, DateTime.UtcNow.AddDays(-1));
                    bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Persistence.KmhDataBackup", "ReserveDir").Contains("PruneClaims");
                    bool ok = n == 1 && !File.Exists(old) && File.Exists(fresh) && wired;
                    return (ok, $"removed={n} old gone={!File.Exists(old)} fresh kept={File.Exists(fresh)} reserve sweeps={wired}");
                }
                finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
            });

            // KMH-Data may own a manifest.txt; overwriting it leaves the backup unverifiable, so no migration can run.
            Check("Backup: a file KMH-Data owns is never overwritten by the backup's own manifest", () =>
            {
                string collide = Path.Combine(KmhDataPaths.Folder, KmhDataBackup.ManifestName);
                bool wouldCopy = KmhDataBackup.WouldBackUp(collide);
                bool distinct = !KmhDataBackup.ManifestName.Equals("manifest.txt", StringComparison.OrdinalIgnoreCase);
                return (!wouldCopy && distinct,
                        !distinct ? "the backup's manifest still uses a name KMH-Data can also use"
                                  : wouldCopy ? "a nested backup manifest would be copied into the next backup"
                                              : $"backup metadata is '{KmhDataBackup.ManifestName}', excluded from the copy");
            });

            Check("Backup: a KMH-Data file called manifest.txt survives a backup and verifies", () =>
            {
                string owners = Path.Combine(KmhDataPaths.Folder, "manifest.txt");
                bool preexisting = File.Exists(owners);
                string saved = preexisting ? File.ReadAllText(owners) : null;
                try
                {
                    File.WriteAllText(owners, "the owner's own manifest, not the backup's");
                    if (!KmhDataBackup.TryCreate("selftest-manifest-collision", out string dir, out string err))
                        return (false, $"backup failed: {err}");
                    string copied = Path.Combine(dir, "manifest.txt");
                    bool kept = File.Exists(copied)
                             && File.ReadAllText(copied) == "the owner's own manifest, not the backup's";
                    bool verified = KmhDataBackup.Verify(dir, out string why);
                    return (kept && verified,
                            !kept ? "THE OWNER'S FILE WAS OVERWRITTEN BY THE BACKUP'S MANIFEST"
                                  : verified ? "copied intact, and the backup still verifies" : $"did not verify: {why}");
                }
                finally
                {
                    try { if (preexisting) File.WriteAllText(owners, saved); else File.Delete(owners); } catch { }
                }
            });

            Check("Backup: the manifest names the build, schema and generation that wrote it", () =>
            {
                if (!KmhDataBackup.TryCreate("selftest-identity", out string dir, out string err))
                    return (false, $"backup failed: {err}");
                try
                {
                    string manifest = File.ReadAllText(Path.Combine(dir, KmhDataBackup.ManifestName));
                    bool build = manifest.Contains($"build: {KmhVersion.Build} ({KmhVersion.BuildTag})");
                    bool proto = manifest.Contains($"protocol: {KmhVersion.Protocol}");
                    bool schema = manifest.Contains($"config-schema: {KmhVersion.ConfigSchema}")
                               && manifest.Contains($"data-schema: {KmhVersion.DataSchema}");
                    bool gen = manifest.Contains("data-generation: ");
                    bool id = manifest.Contains("backup-id: ");
                    bool hashed = manifest.Contains("hash: sha256");
                    bool ok = build && proto && schema && gen && id && hashed;
                    return (ok, ok ? "build, protocol, both schemas, generation, id and hash algorithm are all recorded"
                                  : $"build={build}, protocol={proto}, schema={schema}, generation={gen}, id={id}, hashed={hashed}");
                }
                finally { TryDelete(dir); }
            });

            Check("Backup: every file carries a hash, and a changed byte is caught", () =>
            {
                if (!KmhDataBackup.TryCreate("selftest-verify", out string dir, out string err))
                    return (false, $"backup failed: {err}");
                try
                {
                    bool cleanVerifies = KmhDataBackup.Verify(dir, out string verifyErr);
                    if (!cleanVerifies) return (false, $"a fresh backup did not verify: {verifyErr}");

                    // Corrupt one file without changing its length, so only the hash can notice.
                    string victim = FirstDataFile(dir);
                    if (victim == null) return (false, "the backup contained no data file to corrupt");
                    byte[] bytes = File.ReadAllBytes(victim);
                    if (bytes.Length == 0) return (false, "the chosen file was empty");
                    bytes[bytes.Length - 1] ^= 0xFF;
                    File.WriteAllBytes(victim, bytes);

                    bool caught = !KmhDataBackup.Verify(dir, out string corruptErr);
                    bool named = corruptErr != null && corruptErr.IndexOf("changed", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool ok = caught && named;
                    return (ok, ok ? "a same-length edit is caught by hash and named"
                                  : $"caught={caught}, namesTheFile={named} ({corruptErr})");
                }
                finally { TryDelete(dir); }
            });

            Check("Restore: a backup that fails verification is refused before live data is touched", () =>
            {
                string fake = Scratch("bad-backup");
                try
                {
                    Directory.CreateDirectory(fake);
                    File.WriteAllText(Path.Combine(fake, "Treasury.json"), "{}");
                    // Names a file that is not there: exactly what a truncated copy looks like.
                    File.WriteAllText(Path.Combine(fake, "manifest.txt"),
                        "KMH-Data backup\nhash: sha256\n\nTreasury.json\t2\t" + "0".PadLeft(64, '0') + "\nGone.json\t5\tdeadbeef\n");

                    bool verified = KmhDataBackup.Verify(fake, out string why);
                    bool namesBoth = why != null && why.IndexOf("Gone.json", StringComparison.Ordinal) >= 0;
                    // Restore must run this same verification before it writes anything live.
                    bool restoreVerifies = KmhIlReader.CallsMadeBy("KMHServerAddon.Persistence.KmhDataBackup", "Restore", 4, null).Contains("Verify");
                    bool ok = !verified && namesBoth && restoreVerifies;
                    return (ok, ok ? "the missing and the mismatched file are both named, and Restore verifies first"
                                  : $"refused={!verified}, namesMissing={namesBoth}, restoreVerifies={restoreVerifies} ({why})");
                }
                finally { TryDelete(fake); }
            });

            // A crash right after a backup can leave its manifest empty or cut short; "kmh restore .." named the server folder.
            Check("Restore: an empty or cut-off manifest is refused, and a restore names a backup, never a path", () =>
            {
                string empty = Scratch("empty-manifest"), cut = Scratch("cut-manifest");
                try
                {
                    Directory.CreateDirectory(empty);
                    File.WriteAllText(Path.Combine(empty, "manifest.txt"), "KMH-Data backup\nfiles: 3\nhash: sha256\n\n");
                    Directory.CreateDirectory(cut);
                    File.WriteAllText(Path.Combine(cut, "Treasury.json"), "{}");
                    File.WriteAllText(Path.Combine(cut, "manifest.txt"), "KMH-Data backup\nfiles: 3\nhash: sha256\n\nTreasury.json\t2\t\n");
                    bool emptyRefused = !KmhDataBackup.Verify(empty, out string emptyWhy);
                    bool cutRefused = !KmhDataBackup.Verify(cut, out string cutWhy);
                    bool noPaths = KmhDataBackup.ResolvePath("..") == null && KmhDataBackup.ResolvePath(".") == null
                                && KmhDataBackup.ResolvePath(@"..\KMH-Data") == null && KmhDataBackup.ResolvePath("../x") == null;
                    // A new backup outlives its own prune however the clock stands, and a restored server reads its own settings.
                    List<string> copy = KmhIlReader.CallsMadeBy("KMHServerAddon.Persistence.KmhDataBackup", "CopyLocked");
                    bool pinned = copy.IndexOf("Pin") >= 0 && copy.IndexOf("Pin") < copy.IndexOf("Prune");
                    List<string> boot = KmhIlReader.CallsMadeBy("KMHServerAddon.Main_", "RunKmhBoot");
                    List<string> step = KmhIlReader.CallsMadeBy("KMHServerAddon.Main_", "ValidateConfigsThenLoadMaintenance");
                    int restoredAt = boot.IndexOf("ApplyPendingRestore");
                    bool reloads = restoredAt >= 0 && restoredAt + 1 < boot.Count && boot[restoredAt + 1] == "ValidateConfigsThenLoadMaintenance"
                                && step.IndexOf("ValidateAll") >= 0 && step.LastIndexOf("Reload") > step.IndexOf("ValidateAll");
                    bool ok = emptyRefused && cutRefused && noPaths && pinned && reloads;
                    return (ok, $"empty refused={emptyRefused} ({emptyWhy}); cut refused={cutRefused} ({cutWhy}); paths refused={noPaths}; "
                              + $"new backup pinned through its prune={pinned}; settings reloaded after a restore={reloads}");
                }
                finally { TryDelete(empty); TryDelete(cut); }
            });

            Check("Backup: a backup taken before the stores load does not flush empty ones over the data", () =>
            {
                KmhReadyState was = KmhReadiness.State;
                string probe = KmhDataPaths.TreasuryMetaFile;
                string original = File.Exists(probe) ? File.ReadAllText(probe) : null;
                // Stands in for a real server's data: what is on disk is the truth, and memory holds nothing yet.
                const string sentinel = "{\"kmh-selftest-preload-sentinel\":true}";
                try
                {
                    File.WriteAllText(probe, sentinel);

                    // Exactly the pre-restore backup's position in boot: stores are declared, none has loaded.
                    KmhReadiness.ResetForTest(KmhReadyState.Starting);
                    if (!KmhDataBackup.TryCreate("selftest-preload", out string dir, out string err))
                        return (false, $"backup failed: {err}");
                    TryDelete(dir);

                    bool untouched = File.Exists(probe) && File.ReadAllText(probe) == sentinel;
                    return (untouched, untouched ? "the file on disk is exactly as it was found"
                                                 : "the backup flushed a not-yet-loaded store over live data");
                }
                finally
                {
                    KmhReadiness.ResetForTest(was); if (was == KmhReadyState.Ready) KmhReadiness.Ready();
                    try { if (original != null) File.WriteAllText(probe, original); else File.Delete(probe); } catch { }
                }
            });

            Check("Restore: what a backup deliberately omits is carried across, not destroyed", () =>
            {
                // A backup holds no copy of these, so deleting them on rollback is pure loss - including its own Debug log.
                var carried = new List<string>();
                foreach (string folder in new[] { "Snapshots", "Debug", "Support", "MediaCache", "Tools" })
                {
                    string probe = Path.Combine(KmhDataPaths.Folder, folder, "probe.txt");
                    if (KmhDataBackup.WouldBackUp(probe)) return (false, $"{folder} is backed up after all - this test is out of date");
                    if (KmhDataBackup.SurvivesRestore(probe)) carried.Add(folder);
                }
                bool ok = carried.Count == 5;
                return (ok, ok ? "Snapshots, Debug, Support, MediaCache and Tools all survive a rollback"
                              : "carried across: " + string.Join(", ", carried));
            });

            // File.Copy gives a copied signing key the backup folder's access list instead of its own.
            Check("Backup: a key file's copy is readable only by this account, like the key itself", () =>
            {
                string probe = Path.Combine(KmhDataPaths.Folder, "Identity", "selftest-probe-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".key");
                string dir = null;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(probe));
                    File.WriteAllText(probe, "not a key");
                    if (!KmhDataBackup.TryCreate("selftest-keyacl", out dir, out string err)) return (false, "backup failed: " + err);
                    string copy = Path.Combine(dir, "Identity", Path.GetFileName(probe));
                    if (!File.Exists(copy)) return (false, "the probe was not backed up");
                    bool tight;
                    string seen;
                    if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
                    {
                        var acl = new FileInfo(copy).GetAccessControl();
                        int rules = acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Count;
                        tight = acl.AreAccessRulesProtected && rules == 1;
                        seen = $"protected={acl.AreAccessRulesProtected} rules={rules}";
                    }
                    else
                    {
                        UnixFileMode mode = File.GetUnixFileMode(copy);
                        tight = mode == (UnixFileMode.UserRead | UnixFileMode.UserWrite);
                        seen = "mode=" + mode;
                    }
                    return (tight, seen);
                }
                finally
                {
                    try { File.Delete(probe); } catch { }
                    if (dir != null) try { Directory.Delete(dir, true); } catch { }
                }
            });

            // A copy the Windows service limited to its own account could not be read, so not restored, once it was removed.
            Check("Backup: under the Windows service a key file's copy stays readable by the account that installed it", () =>
            {
                if (!OperatingSystem.IsWindows()) return (true, "Windows only");
                string owner = TestOwnerSid;
                string before = Environment.GetEnvironmentVariable(Features.Global.KmhServerKey.ServiceOwnerVariable);
                string probe = Path.Combine(KmhDataPaths.Folder, "Identity", "selftest-probe-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".key");
                string dir = null;
                try
                {
                    Environment.SetEnvironmentVariable(Features.Global.KmhServerKey.ServiceOwnerVariable, owner);
                    Directory.CreateDirectory(Path.GetDirectoryName(probe));
                    File.WriteAllText(probe, "not a key");
                    if (!KmhDataBackup.TryCreate("selftest-keyacl-service", out dir, out string err)) return (false, "backup failed: " + err);
                    string copy = Path.Combine(dir, "Identity", Path.GetFileName(probe));
                    if (!File.Exists(copy)) return (false, "the probe was not backed up");
                    (bool isProtected, List<string> rules) = Rules(copy);
                    string me = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
                    bool ok = isProtected && rules.Count == 2 && rules.Contains(me + ":FullControl") && rules.Contains(owner + ":FullControl");
                    return (ok, $"protected={isProtected} rules={string.Join(", ", rules)}");
                }
                finally
                {
                    Environment.SetEnvironmentVariable(Features.Global.KmhServerKey.ServiceOwnerVariable, before);
                    try { File.Delete(probe); } catch { }
                    if (dir != null) try { Directory.Delete(dir, true); } catch { }
                }
            });

            // Setup leaves a service's key as owner + service; the service may not rewrite it, and needs not.
            Check("Credentials: a key file limited to the service and its owner is left as it is; without the service the owner's entry goes", () =>
            {
                if (!OperatingSystem.IsWindows()) return (true, "Windows only");
                string owner = TestOwnerSid;
                string before = Environment.GetEnvironmentVariable(Features.Global.KmhServerKey.ServiceOwnerVariable);
                string probe = Path.Combine(KmhDataPaths.Folder, "Identity", "selftest-limited-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".key");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(probe));
                    File.WriteAllText(probe, "not a key");
                    var info = new FileInfo(probe);
                    var acl = info.GetAccessControl();
                    acl.SetAccessRuleProtection(true, false);
                    foreach (System.Security.AccessControl.FileSystemAccessRule e in acl.GetAccessRules(true, false, typeof(System.Security.Principal.SecurityIdentifier))) acl.RemoveAccessRuleAll(e);
                    acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User,
                        System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
                    acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier(owner),
                        System.Security.AccessControl.FileSystemRights.Modify, System.Security.AccessControl.AccessControlType.Allow));
                    info.SetAccessControl(acl);

                    Environment.SetEnvironmentVariable(Features.Global.KmhServerKey.ServiceOwnerVariable, owner);
                    Features.Global.KmhServerKey.Restrict(probe);
                    (_, List<string> kept) = Rules(probe);
                    Environment.SetEnvironmentVariable(Features.Global.KmhServerKey.ServiceOwnerVariable, null);
                    Features.Global.KmhServerKey.Restrict(probe);
                    (_, List<string> alone) = Rules(probe);
                    bool ok = kept.Count == 2 && kept.Contains(owner + ":Modify, Synchronize") && alone.Count == 1 && !alone.Exists(x => x.StartsWith(owner, StringComparison.Ordinal));
                    return (ok, $"with the service: {string.Join(", ", kept)}; without: {string.Join(", ", alone)}");
                }
                finally
                {
                    Environment.SetEnvironmentVariable(Features.Global.KmhServerKey.ServiceOwnerVariable, before);
                    try { File.Delete(probe); } catch { }
                }
            });

            Check("Credentials: a group named as the service's owner is ignored, so a key never opens to a group", () =>
            {
                if (!OperatingSystem.IsWindows()) return (true, "Windows only");
                string before = Environment.GetEnvironmentVariable(Features.Global.KmhServerKey.ServiceOwnerVariable);
                string probe = Path.Combine(KmhDataPaths.Folder, "Identity", "selftest-group-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".key");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(probe));
                    File.WriteAllText(probe, "not a key");
                    Environment.SetEnvironmentVariable(Features.Global.KmhServerKey.ServiceOwnerVariable, "S-1-5-32-545");
                    Features.Global.KmhServerKey.Restrict(probe);
                    (bool isProtected, List<string> rules) = Rules(probe);
                    string me = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
                    return (isProtected && rules.Count == 1 && rules[0] == me + ":FullControl", $"protected={isProtected} rules={string.Join(", ", rules)}");
                }
                finally
                {
                    Environment.SetEnvironmentVariable(Features.Global.KmhServerKey.ServiceOwnerVariable, before);
                    try { File.Delete(probe); } catch { }
                }
            });

            // Inherited access makes the bot token readable by every local account and writable by any signed-in one.
            Check("Credentials: the Discord config holding the bot token is readable only by this account once loaded", () =>
            {
                string path = KmhDataPaths.DiscordConfigFile;
                bool created = !File.Exists(path);
                try
                {
                    if (created) { Directory.CreateDirectory(Path.GetDirectoryName(path)); File.WriteAllText(path, "{}"); }
                    Features.Discord.DiscordConfig.LoadOrDefault();
                    if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
                    {
                        var acl = new FileInfo(path).GetAccessControl();
                        int rules = acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Count;
                        return (acl.AreAccessRulesProtected && rules == 1, $"protected={acl.AreAccessRulesProtected} rules={rules}");
                    }
                    UnixFileMode mode = File.GetUnixFileMode(path);
                    return (mode == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "mode=" + mode);
                }
                finally { if (created) try { File.Delete(path); } catch { } }
            });

            // Matching these folder names anywhere in the absolute path makes a server under bin\Debug back up nothing.
            Check("Backup: a server installed under a folder named Debug or Support still backs up its data", () =>
            {
                var lost = new List<string>();
                foreach (string ancestor in new[] { "Debug", "Support", "Snapshots", "MediaCache", "Tools" })
                {
                    string root = Path.Combine(Path.GetTempPath(), ancestor, "srv", "KMH-Data");
                    string live = Path.Combine(root, "Treasury", "Treasury.json");
                    if (!KmhDataBackup.WouldBackUp(root, live) || KmhDataBackup.SurvivesRestore(root, live)) lost.Add(ancestor);
                    if (KmhDataBackup.WouldBackUp(root, Path.Combine(root, ancestor, "x.txt"))) lost.Add(ancestor + "/ inside");
                }
                return (lost.Count == 0, lost.Count == 0 ? "only KMH-Data's own Debug, Support, Snapshots and MediaCache are left out"
                                                         : "wrong under: " + string.Join(", ", lost));
            });

            // The folder name is a second and a reason, and the migration journal stores that name to find its backup later.
            Check("Backup: two backups taken in the same second are two backups, not one merged folder", () =>
            {
                var made = new List<string>();
                try
                {
                    for (int i = 0; i < 4; i++)
                    {
                        if (!KmhDataBackup.TryCreate("selftest-collision", out string dir, out string err))
                            return (false, $"backup {i + 1} failed: {err}");
                        made.Add(dir);
                    }
                    var distinct = new HashSet<string>(made, StringComparer.OrdinalIgnoreCase);
                    bool unique = distinct.Count == made.Count;
                    bool allExist = made.TrueForAll(Directory.Exists);
                    // A merged folder still parses, so the stamp has to survive whatever makes the name unique.
                    bool stamped = made.TrueForAll(d => KmhDataBackup.StampUtcIso(Path.GetFileName(d)).Length > 0);
                    bool ok = unique && allExist && stamped;
                    return (ok, ok ? $"{made.Count} same-reason backups produced {distinct.Count} distinct, readable folders"
                                  : $"distinct={distinct.Count}/{made.Count}, allExist={allExist}, stampParses={stamped}");
                }
                finally { foreach (string d in made) TryDelete(d); }
            });

            // The status file lists backups every minute, so a finished one's size is kept; one still being written is not.
            Check("Backup: a listed backup is re-measured while it has no manifest and whenever its folder changes", () =>
            {
                string dir = Path.Combine(KmhDataPaths.BackupRoot, "20000101-000000-selftest-sizes-" + Guid.NewGuid().ToString("N").Substring(0, 6));
                try
                {
                    Directory.CreateDirectory(Path.Combine(dir, "Sub"));
                    File.WriteAllText(Path.Combine(dir, "a.json"), "{}");
                    int Files() => KmhDataBackup.List().Find(b => b.Name == Path.GetFileName(dir)).Files;
                    int first = Files();
                    File.WriteAllText(Path.Combine(dir, "Sub", "b.json"), "{}");
                    int unfinished = Files();
                    File.WriteAllText(Path.Combine(dir, KmhDataBackup.ManifestName), "KMH-Data backup\n");
                    int finished = Files();
                    File.WriteAllText(Path.Combine(dir, "Sub", "c.json"), "{}");
                    int kept = Files();
                    File.WriteAllText(Path.Combine(dir, "d.json"), "{}");
                    int changed = Files();
                    bool ok = first == 1 && unfinished == 2 && finished == 3 && kept == 3 && changed == 5;
                    return (ok, $"files: first={first} unfinished={unfinished} finished={finished} keptWhileUnchanged={kept} afterFolderChange={changed}");
                }
                finally { TryDelete(dir); }
            });

            // Retention sorts snapshots by the time in the folder name, so an unreadable name prunes the wrong one.
            Check("Snapshot: snapshots taken in the same minute keep their own folders and stay sortable", () =>
            {
                string parent = Scratch("snapleaf");
                try
                {
                    string baseName = KmhSnapshot.FolderName(null);
                    var made = new List<string>();
                    for (int i = 0; i < 3; i++)
                    {
                        string d = KmhSnapshot.ReserveLeaf(parent, baseName, named: false);
                        Directory.CreateDirectory(d);
                        made.Add(d);
                    }
                    bool unique = new HashSet<string>(made, StringComparer.OrdinalIgnoreCase).Count == made.Count;
                    // A named snapshot is an identity the caller chose, so it must NOT be made unique.
                    string named1 = KmhSnapshot.ReserveLeaf(parent, "match-42", named: true);
                    Directory.CreateDirectory(named1);
                    string named2 = KmhSnapshot.ReserveLeaf(parent, "match-42", named: true);
                    bool namedStable = string.Equals(named1, named2, StringComparison.OrdinalIgnoreCase);
                    bool secondsInName = baseName.Length == KmhSnapshot.LeafFormat.Length;
                    bool ok = unique && namedStable && secondsInName;
                    return (ok, ok ? $"3 auto snapshots kept 3 folders; a named one stays '{Path.GetFileName(named1)}'"
                                  : $"unique={unique}, namedStable={namedStable}, secondsInName={secondsInName}");
                }
                finally { TryDelete(parent); }
            });

            // A migration rewrites data no restore can reconstruct, so the override must not survive one use.
            Check("Migration: the force-without-backup override is consumed, never left armed", () =>
            {
                string token = KmhDataPaths.ForceMigrationFile;
                try
                {
                    bool withoutToken = KmhDataMeta.TakeForceMigrationToken();
                    File.WriteAllText(token, "forced by selftest");
                    bool firstUse  = KmhDataMeta.TakeForceMigrationToken();
                    bool secondUse = KmhDataMeta.TakeForceMigrationToken();
                    bool gone = !File.Exists(token);
                    bool ok = !withoutToken && firstUse && !secondUse && gone;
                    return (ok, ok ? "absent reads false, one use consumes it, the next boot is refused again"
                                  : $"absent={withoutToken}, firstUse={firstUse}, secondUse={secondUse}, consumed={gone}");
                }
                finally { try { if (File.Exists(token)) File.Delete(token); } catch { } }
            });

            // A send reaching the transport is not receipt, so the queue must survive it and only an ack may clear it.
            Check("Notices: only an acknowledgement removes a queued notice, and acking twice is harmless", () =>
            {
                const string who = "selftest-ack-user";
                const string other = "selftest-ack-other";
                try
                {
                    Features.Notifications.NotificationStore.ClearUser(who);
                    Features.Notifications.NotificationStore.ClearUser(other);
                    Features.Notifications.NotificationStore.Enqueue(who, "neutral", "one", "first");
                    Features.Notifications.NotificationStore.Enqueue(who, "neutral", "two", "second");
                    Features.Notifications.NotificationStore.Enqueue(other, "neutral", "theirs", "not yours");

                    var mine = Features.Notifications.NotificationStore.PeekForUser(who);
                    bool peekKeeps = mine.Count == 2
                        && Features.Notifications.NotificationStore.PeekForUser(who).Count == 2;
                    bool haveIds = mine.TrueForAll(n => !string.IsNullOrEmpty(n.Id));

                    string firstId = mine[0].Id;
                    int removed = Features.Notifications.NotificationStore.AckDelivered(who, new List<string> { firstId });
                    bool removedOne = removed == 1
                        && Features.Notifications.NotificationStore.PeekForUser(who).Count == 1;
                    // Idempotent: a repeated ack is what a lost reply looks like from the client's side.
                    bool twiceHarmless = Features.Notifications.NotificationStore.AckDelivered(who, new List<string> { firstId }) == 0
                        && Features.Notifications.NotificationStore.PeekForUser(who).Count == 1;
                    // Another player's id must not clear anything of theirs - the ack is scoped to its own queue.
                    string theirId = Features.Notifications.NotificationStore.PeekForUser(other)[0].Id;
                    bool crossRejected = Features.Notifications.NotificationStore.AckDelivered(who, new List<string> { theirId }) == 0
                        && Features.Notifications.NotificationStore.PeekForUser(other).Count == 1;

                    bool ok = peekKeeps && haveIds && removedOne && twiceHarmless && crossRejected;
                    return (ok, ok ? "peek keeps the queue, one ack removes one, repeats and cross-user acks do nothing"
                                  : $"peekKeeps={peekKeeps}, ids={haveIds}, removedOne={removedOne}, twice={twiceHarmless}, crossUser={crossRejected}");
                }
                finally
                {
                    Features.Notifications.NotificationStore.ClearUser(who);
                    Features.Notifications.NotificationStore.ClearUser(other);
                }
            });

            Check("Notices: an ack rides the next save instead of rewriting the file, and a reload before it gives the notice back under its id", () =>
            {
                const string who = "selftest-ackwrite-user";
                string path = KmhDataPaths.NotificationsFile;
                try
                {
                    Features.Notifications.NotificationStore.ClearUser(who);
                    Features.Notifications.NotificationStore.Enqueue(who, "neutral", "one", "first");
                    string id = Features.Notifications.NotificationStore.PeekForUser(who)[0].Id;
                    bool queuedOnDisk = File.ReadAllText(path).Contains(id);
                    bool acked = Features.Notifications.NotificationStore.AckDelivered(who, new List<string> { id }) == 1;
                    bool notWritten = File.ReadAllText(path).Contains(id) && Features.Notifications.NotificationStore.AckUnsaved;

                    Features.Notifications.NotificationStore.LoadFromDisk();
                    var back = Features.Notifications.NotificationStore.PeekForUser(who);
                    bool sameId = back.Count == 1 && back[0].Id == id;

                    Features.Notifications.NotificationStore.AckDelivered(who, new List<string> { id });
                    Features.Notifications.NotificationStore.SaveIfAcked();
                    bool written = !File.ReadAllText(path).Contains(id) && !Features.Notifications.NotificationStore.AckUnsaved;
                    bool scheduled = KmhIlReader.CallsMadeBy("KMHServerAddon.Maintenance.ExpirySweeper", "Start").Contains("SaveIfAcked");

                    bool ok = queuedOnDisk && acked && notWritten && sameId && written && scheduled;
                    return (ok, ok ? "the ack waits for the next save, a reload re-sends the same id, the minute job writes it"
                                  : $"queuedOnDisk={queuedOnDisk}, acked={acked}, notWritten={notWritten}, sameId={sameId}, written={written}, scheduled={scheduled}");
                }
                finally { Features.Notifications.NotificationStore.ClearUser(who); }
            });

            Check("Restore: an interrupted swap leaves the old data authoritative, never a mix", () =>
            {
                string dataRoot = KmhDataPaths.Folder;
                string previous = dataRoot + ".previous";
                string staging  = dataRoot + ".restoring";
                // Beside the live folder, not in TEMP: Directory.Move cannot cross volumes.
                string moved    = dataRoot + ".selftest-aside";
                if (Directory.Exists(moved)) return (false, "an interrupted run left " + moved + " - remove it and rerun");
                bool hadData = Directory.Exists(dataRoot), aside = false;
                try
                {
                    // The exact state a crash between the two Directory.Move calls leaves behind.
                    if (hadData) { Directory.Move(dataRoot, moved); aside = true; }
                    Directory.CreateDirectory(previous);
                    File.WriteAllText(Path.Combine(previous, "Treasury.json"), "{\"old\":true}");
                    Directory.CreateDirectory(staging);
                    File.WriteAllText(Path.Combine(staging, "Treasury.json"), "{\"new\":true}");

                    KmhDataBackup.FinishInterruptedRestore();

                    bool liveBack = Directory.Exists(dataRoot);
                    bool isOld = liveBack && File.Exists(Path.Combine(dataRoot, "Treasury.json"))
                              && File.ReadAllText(Path.Combine(dataRoot, "Treasury.json")).Contains("old");
                    bool cleaned = !Directory.Exists(staging) && !Directory.Exists(previous);
                    bool ok = liveBack && isOld && cleaned;
                    return (ok, ok ? "the pre-restore data is authoritative again and both scratch folders are gone"
                                  : $"liveRestored={liveBack}, isOldData={isOld}, scratchCleaned={cleaned}");
                }
                finally
                {
                    // On any outcome: the fixture goes and the real folder comes back before the suite reads it again.
                    // A Move that never happened leaves the live data where it is.
                    if (aside || !hadData) { if (Directory.Exists(dataRoot)) Directory.Delete(dataRoot, recursive: true); }
                    if (aside && Directory.Exists(moved)) Directory.Move(moved, dataRoot);
                    if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                    if (Directory.Exists(previous)) Directory.Delete(previous, recursive: true);
                }
            });

            Check("Restore: the backup being restored is pinned while the safety backup prunes to retention", () =>
            {
                if (!KmhDataBackup.TryCreate("selftest-pin", out string dir, out string err)) return (false, "backup: " + err);
                string name = Path.GetFileName(dir);
                bool pinnedDuring = false;
                // Stopped before the safety backup, so nothing live is touched.
                KmhDataBackup.AfterSourcePinnedForTest = n =>
                {
                    pinnedDuring = n == name && KmhDataBackup.IsPinned(n);
                    throw new OperationCanceledException("selftest: stopped before anything is touched");
                };
                try { KmhDataBackup.Restore(name, out _, out _); }
                catch (OperationCanceledException) { }
                finally { KmhDataBackup.AfterSourcePinnedForTest = null; TryDelete(dir); }
                bool released = !KmhDataBackup.IsPinned(name);
                bool ok = pinnedDuring && released;
                return (ok, ok ? "pinned for the restore, released after"
                              : $"pinnedDuring={pinnedDuring}, releasedAfter={released} - THE SAFETY BACKUP CAN PRUNE THE BACKUP BEING RESTORED");
            });

            Check("Restore: a restore that lands names itself in KMH-Data until its generation bump is written", () =>
            {
                string src = null, safety = null;
                try
                {
                    // Restores a backup taken a moment ago, so the data it puts back is the data already there.
                    if (!KmhDataBackup.TryCreate("selftest-land", out src, out string err)) return (false, "backup: " + err);
                    string name = Path.GetFileName(src);
                    if (!KmhDataBackup.Restore(name, out safety, out string why)) return (false, "restore: " + why);
                    string marker = Path.Combine(KmhDataPaths.Folder, KmhDataBackup.RestoredMarkerName);
                    bool named = File.Exists(marker) && File.ReadAllText(marker).Trim() == name && KmhDataBackup.RestoredThisBoot == name;
                    KmhDataBackup.ClearRestoredThisBoot();
                    bool cleared = !File.Exists(marker) && string.IsNullOrEmpty(KmhDataBackup.RestoredThisBoot);
                    bool ok = named && cleared;
                    return (ok, ok ? "the landed restore is named on disk until the bump clears it"
                                  : $"namedOnDisk={named}, clearedAfterBump={cleared}");
                }
                finally
                {
                    KmhDataBackup.ClearRestoredThisBoot();
                    if (src != null) TryDelete(src);
                    if (safety != null) TryDelete(Path.Combine(KmhDataPaths.BackupRoot, safety));
                }
            });

            // Restoring to undo a cheat is the common case, and it must not lift the ban that followed the cheat.
            Check("Restore: a ban issued after the backup is still in force once that backup is restored", () =>
            {
                string src = null, safety = null;
                string bans = KmhDataPaths.BansFile;
                string had = File.Exists(bans) ? File.ReadAllText(bans) : null;
                try
                {
                    if (!KmhDataBackup.TryCreate("selftest-sanction", out src, out string err)) return (false, "backup: " + err);
                    // Same document, different bytes: what the live list holds now that the backup does not.
                    string issued = (had ?? "{}") + "\n ";
                    Directory.CreateDirectory(Path.GetDirectoryName(bans));
                    File.WriteAllText(bans, issued);
                    if (!KmhDataBackup.Restore(Path.GetFileName(src), out safety, out string why)) return (false, "restore: " + why);
                    bool kept = File.Exists(bans) && File.ReadAllText(bans) == issued;
                    return (kept, kept ? "the live ban list came through the restore" : "THE RESTORE PUT BACK THE OLDER BAN LIST");
                }
                finally
                {
                    KmhDataBackup.ClearRestoredThisBoot();
                    if (had != null) File.WriteAllText(bans, had); else if (File.Exists(bans)) File.Delete(bans);
                    if (src != null) TryDelete(src);
                    if (safety != null) TryDelete(Path.Combine(KmhDataPaths.BackupRoot, safety));
                }
            });

            // The ledger is the dispute record: a restore rolls back the value, never the account of what happened.
            Check("Restore: ledger and history written after the backup are kept, and a ledger file that lost lines keeps the backup's copy", () =>
            {
                string src = null, safety = null;
                string id = Guid.NewGuid().ToString("N").Substring(0, 8);
                string day = Path.Combine(KmhDataPaths.LedgerDir, "ledger-19990101-selftest" + id + ".jsonl");
                string later = Path.Combine(KmhHistory.Dir, "selftest-" + id + ".jsonl");
                try
                {
                    Directory.CreateDirectory(KmhDataPaths.LedgerDir);
                    Directory.CreateDirectory(KmhHistory.Dir);
                    File.WriteAllText(day, "{\"note\":\"before the backup\"}\n");
                    string cut = Path.Combine(KmhDataPaths.LedgerDir, "ledger-19990102-selftest" + id + ".jsonl");
                    File.WriteAllText(cut, "{\"note\":\"a\"}\n{\"note\":\"b\"}\n");
                    if (!KmhDataBackup.TryCreate("selftest-records", out src, out string err)) return (false, "backup: " + err);
                    // After the backup: one file appended to, one written for the first time, one cut short.
                    File.AppendAllText(day, "{\"note\":\"after the backup\"}\n");
                    File.WriteAllText(later, "{\"note\":\"history after the backup\"}\n");
                    File.WriteAllText(cut, "{\"note\":\"a\"}\n");
                    if (!KmhDataBackup.Restore(Path.GetFileName(src), out safety, out string why)) return (false, "restore: " + why);
                    bool appended = File.ReadAllText(day).Contains("after the backup");
                    bool newFile = File.Exists(later);
                    bool lostKept = File.Exists(cut + ".from-backup") && File.ReadAllText(cut + ".from-backup").Contains("\"b\"");
                    bool ok = appended && newFile && lostKept;
                    return (ok, $"appendedLineKept={appended} newHistoryKept={newFile} backupCopyOfACutFileKept={lostKept}");
                }
                finally
                {
                    KmhDataBackup.ClearRestoredThisBoot();
                    foreach (string f in Directory.GetFiles(KmhDataPaths.LedgerDir, "*selftest" + id + "*")) try { File.Delete(f); } catch { }
                    try { File.Delete(later); } catch { }
                    if (src != null) TryDelete(src);
                    if (safety != null) TryDelete(Path.Combine(KmhDataPaths.BackupRoot, safety));
                }
            });

            Check("Boot: recovery waits while KMH-Data is damaged, so a restore of the damaged file cannot erase its credits", () =>
            {
                string marker = Path.Combine(Path.GetTempPath(), "kmh-damage-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".txt");
                string had = JsonFileStore.DamageMarkerOverrideForTest;
                try
                {
                    JsonFileStore.DamageMarkerOverrideForTest = marker;
                    bool cleanRuns = KmhBootRecovery.ShouldRun();
                    File.WriteAllText(marker, "Treasury/Treasury.json could not be read");
                    bool damagedWaits = !KmhBootRecovery.ShouldRun();
                    string main = KmhSecurityAuditSelfTest.ReadSource("Main.cs") ?? "";
                    int gate = main.IndexOf("if (Maintenance.KmhBootRecovery.ShouldRun())", StringComparison.Ordinal);
                    int first = main.IndexOf("Maintenance.KmhSeasonReset.RecoverOnBoot();", StringComparison.Ordinal);
                    int last = main.IndexOf("Features.Economy.KmhEconomyReset.RecoverOnBoot();", StringComparison.Ordinal);
                    bool gated = gate >= 0 && first > gate && last > first;
                    bool ok = cleanRuns && damagedWaits && gated;
                    return (ok, ok ? "runs on intact data, waits on damaged data, and every pass sits behind the gate"
                                  : $"runsWhenClean={cleanRuns}, waitsWhenDamaged={damagedWaits}, passesBehindGate={gated}");
                }
                finally
                {
                    JsonFileStore.DamageMarkerOverrideForTest = had;
                    try { File.Delete(marker); } catch { }
                }
            });

            // I-171: after a downgrade and return the advice names the import, never a restore that undoes newer saves.
            Check("Damage advice: a Treasury.json left by an older build names the import, not a restore", () =>
            {
                string marker = Path.Combine(Path.GetTempPath(), "kmh-damage-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".txt");
                string had = JsonFileStore.DamageMarkerOverrideForTest;
                try
                {
                    JsonFileStore.DamageMarkerOverrideForTest = marker;
                    File.WriteAllText(marker, "Treasury/Treasury.json could not be read");
                    JsonFileStore.DamageReported(out string plain);
                    File.WriteAllText(marker, "Treasury (Treasury.json): a single-file Treasury.json sits beside the vault store ... Adopt it with '"
                                            + JsonFileStore.LegacyTreasuryCommand + "' at the console");
                    JsonFileStore.DamageReported(out string legacy);
                    string fix = AdminCommands.KmhDoctor.Collect().Find(f => (f.Text ?? "").StartsWith("A KMH-Data file is damaged", StringComparison.Ordinal)).Fix ?? "";
                    bool ok = plain.Contains("Restore the listed") && legacy.Contains(JsonFileStore.LegacyTreasuryCommand)
                              && !legacy.Contains("Restore the listed") && fix.Contains(JsonFileStore.LegacyTreasuryCommand) && !fix.Contains("kmh restore");
                    return (ok, $"plain='{plain}' legacy='{legacy}' doctor fix='{fix}'");
                }
                finally
                {
                    JsonFileStore.DamageMarkerOverrideForTest = had;
                    try { File.Delete(marker); } catch { }
                }
            });

            // The real KMH-Data is moved aside for each of these and put back whatever happens.
            (bool, string) Aside(Func<string, string, string, (bool, string)> body)
            {
                string dataRoot = KmhDataPaths.Folder;
                string moved = dataRoot + ".selftest-aside";
                // An interrupted run's leftover: swapping it back in would delete this run's data.
                if (Directory.Exists(moved)) return (false, "an interrupted run left " + moved + " - remove it and rerun");
                bool aside = false;
                try
                {
                    if (Directory.Exists(dataRoot)) { Directory.Move(dataRoot, moved); aside = true; }
                    return body(dataRoot, dataRoot + ".previous", dataRoot + ".restoring");
                }
                finally
                {
                    KmhDataBackup.ClearRestoredThisBoot();
                    TryDelete(dataRoot + ".restoring");
                    TryDelete(dataRoot + ".previous");
                    if (aside && Directory.Exists(moved)) { TryDelete(dataRoot); Directory.Move(moved, dataRoot); }
                }
            }
            string Put(string dir, string rel, string text)
            {
                string p = Path.Combine(dir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                File.WriteAllText(p, text);
                return p;
            }
            string Read(string p) => File.Exists(p) ? File.ReadAllText(p) : "(missing)";

            Check("Restore: a crash between the two moves is undone even though boot has already recreated KMH-Data", () => Aside((root, previous, staging) =>
            {
                Put(previous, "Treasury/Treasury.json", "{\"live\":true}");
                Put(staging, "Treasury/Treasury.json", "{\"restored\":true}");
                Put(staging, KmhDataBackup.RestoredMarkerName, "20260101-000000-boot");
                Put(staging, "Snapshots/dispute.json", "evidence");
                // What a boot has made by the time it gets here: the folder scaffolding and this boot's log.
                Directory.CreateDirectory(Path.Combine(root, "Treasury"));
                Put(root, "Debug/KMH-this-boot.log", "log");

                KmhDataBackup.FinishInterruptedRestore();

                string treasury = Read(Path.Combine(root, "Treasury", "Treasury.json"));
                bool live = treasury.Contains("live");
                bool snapshot = File.Exists(Path.Combine(root, "Snapshots", "dispute.json"));
                bool log = File.Exists(Path.Combine(root, "Debug", "KMH-this-boot.log"));
                bool notLanded = string.IsNullOrEmpty(KmhDataBackup.RestoredThisBoot);
                bool cleaned = !Directory.Exists(previous) && !Directory.Exists(staging);
                bool ok = live && snapshot && log && notLanded && cleaned;
                return (ok, ok ? "the live data is back, with the snapshot archive and this boot's log"
                              : $"treasury={treasury}, snapshot={snapshot}, log={log}, landed={!notLanded}, cleaned={cleaned}"
                                + (!live ? " - THE LIVE DATA WAS DELETED" : ""));
            }));

            Check("Restore: a crash between the two moves is undone even after RwtPreflight and default configs wrote into KMH-Data", () => Aside((root, previous, staging) =>
            {
                Put(previous, "Treasury/Treasury.json", "{\"live\":true}");
                Put(staging, "Treasury/Treasury.json", "{\"restored\":true}");
                Put(root, "RwtConfigBackup/ServerConfig.json", "{\"rwt\":true}");
                Put(root, "Config/Economy.json", "{\"defaults\":true}");
                Put(root, "Debug/KMH-this-boot.log", "log");

                KmhDataBackup.FinishInterruptedRestore();

                string treasury = Read(Path.Combine(root, "Treasury", "Treasury.json"));
                bool live = treasury.Contains("live");
                bool cleaned = !Directory.Exists(previous) && !Directory.Exists(staging);
                return (live && cleaned, live ? $"live data back, cleaned={cleaned}" : $"treasury={treasury} - THE LIVE DATA WAS DELETED");
            }));

            Check("Restore: what a merge-back could not move stays in .previous on every later start", () => Aside((root, previous, staging) =>
            {
                Put(root, "Treasury/Treasury.json", "{\"partial\":true}");
                Put(previous, "Guilds.json", "{\"onlycopy\":true}");
                Put(previous, KmhDataBackup.KeepMarkerName, "partial merge-back");
                KmhDataBackup.FinishInterruptedRestore();
                bool kept = File.Exists(Path.Combine(previous, "Guilds.json"));
                return (kept, kept ? "the remainder was kept" : "THE ONLY COPY OF THE LIVE DATA WAS DELETED");
            }));

            Check("Restore: a restore that landed before its boot died still bumps the data generation", () => Aside((root, previous, staging) =>
            {
                Put(root, "Treasury/Treasury.json", "{\"restored\":true}");
                Put(root, KmhDataBackup.RestoredMarkerName, "20260101-000000-boot");
                Put(previous, "Treasury/Treasury.json", "{\"replaced\":true}");

                KmhDataBackup.FinishInterruptedRestore();

                string treasury = Read(Path.Combine(root, "Treasury", "Treasury.json"));
                string landed = KmhDataBackup.RestoredThisBoot;
                bool ok = treasury.Contains("restored") && landed == "20260101-000000-boot" && !Directory.Exists(previous);
                return (ok, ok ? "kept the restored data and owes the bump"
                              : $"treasury={treasury}, restoredThisBoot={landed ?? "null"}, previousLeft={Directory.Exists(previous)}");
            }));

            Check("Restore: logs and snapshots carried out for a swap that never happened go back to KMH-Data", () => Aside((root, previous, staging) =>
            {
                Put(root, "Treasury/Treasury.json", "{\"live\":true}");
                Put(staging, "Treasury/Treasury.json", "{\"restored\":true}");
                Put(staging, "Snapshots/dispute.json", "evidence");

                KmhDataBackup.FinishInterruptedRestore();

                bool live = Read(Path.Combine(root, "Treasury", "Treasury.json")).Contains("live");
                bool snapshot = File.Exists(Path.Combine(root, "Snapshots", "dispute.json"));
                bool ok = live && snapshot && !Directory.Exists(staging) && string.IsNullOrEmpty(KmhDataBackup.RestoredThisBoot);
                return (ok, ok ? "the snapshot archive is back beside the untouched live data"
                              : $"live={live}, snapshot={snapshot}, stagingLeft={Directory.Exists(staging)}");
            }));

            return r;
        }

        private static string FirstDataFile(string dir)
        {
            foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                if (Path.GetFileName(f).Equals(KmhDataBackup.ManifestName, StringComparison.OrdinalIgnoreCase)) continue;
                if (new FileInfo(f).Length > 0) return f;
            }
            return null;
        }

        private static void TryDelete(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
