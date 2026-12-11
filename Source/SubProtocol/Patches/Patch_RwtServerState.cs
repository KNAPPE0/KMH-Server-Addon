#if RWT_RT
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.SubProtocol.Patches
{
    internal static class KmhRwtFiles
    {
        internal static int Written;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _tempDirs = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        private static readonly StringComparison PathCase = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        internal static void WriteText(string path, string text)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
            string tmpDir = TempDir(dir);
            Directory.CreateDirectory(tmpDir);
            string tmp = Path.Combine(tmpDir, Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(tmp, text);
                for (int attempt = 1; ; attempt++)
                {
                    try { File.Move(tmp, path, true); break; }
                    // Windows refuses to replace a file another thread has open (RWT reads whole folders at every login): wait it out.
                    catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && attempt < 12 && OperatingSystem.IsWindows()) { Thread.Sleep(10 * attempt); }
                }
                Interlocked.Increment(ref Written);
            }
            catch
            {
                try { File.Delete(tmp); } catch (Exception) { }
                throw;
            }
        }

        // RWT lists its data folders and zips Assets whole, so the copy is written beside Assets, where Assets really is:
        // a Linux install links it from a read-only app folder, and a move across disks would not be atomic.
        internal static string TempDir(string dir)
            => _tempDirs.GetOrAdd(dir, d =>
            {
                string real = RealPath(d);
                string assets = string.IsNullOrEmpty(Master.AssetsPath) ? null : RealPath(Master.AssetsPath);
                string root = assets == null ? null : Path.GetDirectoryName(assets);
                if (root != null && Under(real, root))
                {
                    string beside = Path.Combine(root, ".kmh-tmp");
                    try { Directory.CreateDirectory(beside); return beside; }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
                }
                return Path.Combine(real, ".kmh-tmp");
            });

        internal static string RealPath(string path)
        {
            string full = Path.GetFullPath(path);
            string cur = Path.GetPathRoot(full) ?? "";
            foreach (string part in full.Substring(cur.Length).Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                cur = Path.Combine(cur, part);
                try { FileSystemInfo target = new DirectoryInfo(cur).ResolveLinkTarget(true); if (target != null) cur = Path.GetFullPath(target.FullName); }
                catch (Exception) { }
            }
            return cur;
        }

        private static bool Under(string path, string root)
            => path.Equals(root, PathCase) || (path.StartsWith(root, PathCase) && (path[root.Length] == Path.DirectorySeparatorChar || path[root.Length] == Path.AltDirectorySeparatorChar || root.EndsWith(Path.DirectorySeparatorChar)));

        internal static void ResetForTest() => _tempDirs.Clear();
    }

    // RWT rewrites user, colony, site, map-object and market files in place while other threads read them, so a login or a
    // stop mid-write sees a cut-off file and drops the player.
    [HarmonyPatch]
    internal static class Patch_Serializer_AtomicFiles
    {
        private static readonly MethodInfo Write = AccessTools.Method(typeof(File), nameof(File.WriteAllText), new[] { typeof(string), typeof(string) });
        private static readonly MethodInfo Atomic = AccessTools.Method(typeof(KmhRwtFiles), nameof(KmhRwtFiles.WriteText));
        internal static int Replaced;

        private static MethodBase TargetMethod() => AccessTools.Method(AccessTools.TypeByName("RTShared.Misc.Serializer"), "SerializeToFile");
        private static bool Prepare() => TargetMethod() != null;

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            foreach (CodeInstruction ci in code)
            {
                if (ci.Calls(Write)) { ci.opcode = OpCodes.Call; ci.operand = Atomic; Replaced++; }
                yield return ci;
            }
        }
    }

    // RWT opens files without letting them be replaced, so a read that lands in another thread's swap fails and drops that player.
    // Only methods that write nothing and change nothing before their last read are run again, so a retry repeats nothing.
    internal static class KmhRwtReads
    {
        internal const int MaxTries = 8;
        [ThreadStatic] private static int _depth;
        internal static int Retried;
        private static List<MethodInfo> _readers;

        internal static List<MethodBase> Targets(bool returnsValue)
            => Readers().Where(m => (m.ReturnType != typeof(void)) == returnsValue).Cast<MethodBase>().ToList();

        internal static List<MethodInfo> Readers()
        {
            if (_readers != null) return _readers;
            var found = new List<MethodInfo>();
            // RTShared too: the login's own user-file load lives there.
            foreach (Assembly rwt in new[] { typeof(PM_Login).Assembly, AccessTools.TypeByName("RTShared.Misc.Serializer")?.Assembly }.Where(a => a != null).Distinct())
                foreach (Type t in AccessTools.GetTypesFromAssembly(rwt))
                    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(t))
                        if (!m.IsAbstract && !m.IsGenericMethodDefinition && m.GetMethodBody() != null && RereadSafe(m)) found.Add(m);
            return _readers = found;
        }

        internal static bool RereadSafe(MethodBase m)
        {
            int i = 0, lastRead = -1, firstEffect = int.MaxValue;
            try
            {
                foreach (KeyValuePair<OpCode, object> ci in PatchProcessor.ReadMethodBody(m))
                {
                    char k = Kind(ci.Key, ci.Value);
                    if (k == 'c') k = Effects(ci.Value as MethodBase, 0) ? 'e' : '-';
                    switch (k)
                    {
                        case 'r': lastRead = i; break;
                        case 'w': return false;
                        case 'e': if (firstEffect == int.MaxValue) firstEffect = i; break;
                    }
                    i++;
                }
            }
            catch (Exception) { return false; }
            return lastRead >= 0 && firstEffect > lastRead;
        }

        private static readonly Dictionary<MethodBase, bool> _effects = new Dictionary<MethodBase, bool>();

        // Whether an RWT method, or anything RWT it calls, writes, sends or changes state; unknown counts as yes.
        private static bool Effects(MethodBase m, int depth)
        {
            if (m == null || depth > 8 || m.GetMethodBody() == null) return true;
            if (_effects.TryGetValue(m, out bool known)) return known;
            _effects[m] = true;
            bool any = false;
            try
            {
                foreach (KeyValuePair<OpCode, object> ci in PatchProcessor.ReadMethodBody(m))
                {
                    char k = Kind(ci.Key, ci.Value);
                    if (k == 'w' || k == 'e' || (k == 'c' && Effects(ci.Value as MethodBase, depth + 1))) { any = true; break; }
                }
            }
            catch (Exception) { any = true; }
            return _effects[m] = any;
        }

        // r: reads a file RWT writes; w: touches the disk any other way; e: changes state or sends; c: other RWT code; '-': none of these.
        internal static char Kind(OpCode op, object operand)
        {
            if (op == OpCodes.Stsfld || op == OpCodes.Stfld) return operand is FieldInfo f && (f.DeclaringType?.Name.StartsWith("<", StringComparison.Ordinal) ?? false) ? '-' : 'e';
            if (!(operand is MethodBase c)) return '-';
            string owner = c.DeclaringType?.FullName ?? "", name = c.Name;
            if (owner == "RTShared.Misc.Serializer") return name == "SerializeFromFile" ? 'r' : name == "SerializeToFile" ? 'w' : '-';
            if (owner == "System.IO.File") return name == "ReadAllText" || name == "ReadAllBytes" ? 'r' : name == "Exists" ? '-' : 'w';
            if (owner == "System.IO.FileStream" || owner.StartsWith("System.IO.Compression", StringComparison.Ordinal)) return 'w';
            if (owner == "System.IO.Directory") return name == "GetFiles" || name == "Exists" || name == "GetDirectories" ? '-' : 'w';
            if (owner == "RTShared.Misc.Printer" || c.IsConstructor || name.StartsWith("get_", StringComparison.Ordinal)) return '-';
            if (name.StartsWith("set_", StringComparison.Ordinal)) return c.IsStatic ? 'e' : '-';
            string asm = c.DeclaringType?.Assembly.GetName().Name ?? "";
            if (asm == "RTNetwork")
                return name.StartsWith("Get", StringComparison.Ordinal) || name.StartsWith("Is", StringComparison.Ordinal) || name.StartsWith("Has", StringComparison.Ordinal) ? 'c' : 'e';
            return asm == "RTServer" || asm == "RTShared" || (c.DeclaringType != null && c.DeclaringType.Assembly == CodeForTest) ? 'c' : '-';
        }

        internal static Assembly CodeForTest;

        internal static bool IsSwap(Exception e) => e is IOException && (e.HResult & 0xFFFF) == 32 && OperatingSystem.IsWindows();

        internal static Exception Again(Exception e, MethodBase m, object instance, object[] args, out object result)
        {
            result = null;
            if (!IsSwap(e) || _depth >= MaxTries) return e;
            _depth++;
            try
            {
                Thread.Sleep(10 * _depth);
                Interlocked.Increment(ref Retried);
                result = m.Invoke(instance, args);
                return null;
            }
            catch (TargetInvocationException t) { return t.InnerException ?? t; }
            finally { _depth--; }
        }
    }

    [HarmonyPatch]
    internal static class Patch_RwtReads_SwapRetry
    {
        private static IEnumerable<MethodBase> TargetMethods() => KmhRwtReads.Targets(returnsValue: true);
        private static bool Prepare() => KmhRwtReads.Targets(returnsValue: true).Count > 0;

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception, MethodBase __originalMethod, object __instance, object[] __args, ref object __result)
        {
            if (__exception == null) return null;
            Exception left = KmhRwtReads.Again(__exception, __originalMethod, __instance, __args, out object result);
            if (left == null) __result = result;
            return left;
        }
    }

    [HarmonyPatch]
    internal static class Patch_RwtReads_SwapRetryVoid
    {
        private static IEnumerable<MethodBase> TargetMethods() => KmhRwtReads.Targets(returnsValue: false);
        private static bool Prepare() => KmhRwtReads.Targets(returnsValue: false).Count > 0;

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception, MethodBase __originalMethod, object __instance, object[] __args)
            => __exception == null ? null : KmhRwtReads.Again(__exception, __originalMethod, __instance, __args, out _);
    }

    // RWT's market runs on every buyer's own thread with no lock: two buyers both get one listing and the seller is paid twice.
    [HarmonyPatch]
    internal static class Patch_PM_Market_Lock
    {
        private static readonly object _market = new object();
        internal static object Gate => _market;

        internal static Type Manager => RwtPackets.Manager("PM_Market");
        private static MethodBase TargetMethod() => AccessTools.Method(Manager, "Receive");
        private static bool Prepare() => Manager != null && TargetMethod() != null;

        [HarmonyPrefix]
        private static void Prefix(ref bool __state) => Monitor.Enter(_market, ref __state);

        [HarmonyFinalizer]
        private static Exception Finalizer(bool __state, Exception __exception)
        {
            if (__state) Monitor.Exit(_market);
            return __exception;
        }

        internal static IEnumerable<object> Entries()
            => (Traverse.Create(AccessTools.Property(typeof(Master), "MarketFile")?.GetValue(null)).Property("Entries").GetValue() as IEnumerable)?.Cast<object>() ?? Enumerable.Empty<object>();
    }

    // RWT's road and river lists are live lists: a login serialises them while another player's road edit changes them,
    // and the login drops with "collection was modified"; a map object deleted between a login's listing and its read
    // drops it too. Edits take turns with those reads (Patch_RwtWorldLists_Read); logins only read, so they run together.
    [HarmonyPatch]
    internal static class Patch_RwtWorldLists_Lock
    {
        internal static readonly ReaderWriterLockSlim Gate = new ReaderWriterLockSlim(LockRecursionPolicy.SupportsRecursion);

        internal static IEnumerable<MethodBase> Targets()
        {
            foreach (string pm in new[] { "PM_Roads", "PM_Rivers", "PM_WorldObject" })
            {
                Type t = RwtPackets.Manager(pm);
                MethodBase m = t == null ? null : AccessTools.DeclaredMethod(t, "Receive");
                if (m != null) yield return m;
            }
        }

        private static IEnumerable<MethodBase> TargetMethods() => Targets();
        private static bool Prepare() => Targets().Any();

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(ref bool __state)
        {
            Gate.EnterWriteLock();
            __state = true;
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(bool __state, Exception __exception)
        {
            if (__state) Gate.ExitWriteLock();
            return __exception;
        }
    }

    // A login holds the read only while it lists map objects and copies the road and river lists, not while it reads
    // every settlement and player file and serialises the lot: held that long, each edit waited out whole logins and
    // the logins behind it queued for the edit.
    [HarmonyPatch]
    internal static class Patch_RwtWorldLists_Read
    {
        internal static IEnumerable<MethodBase> Targets()
        {
            foreach ((string pm, string get) in new[] { ("PM_WorldObject", "GetAllWorldObjects"), ("PM_Roads", "GetAllRoads"), ("PM_Rivers", "GetAllRivers") })
            {
                Type t = RwtPackets.Manager(pm);
                MethodBase m = t == null ? null : AccessTools.DeclaredMethod(t, get);
                if (m != null) yield return m;
            }
        }

        private static IEnumerable<MethodBase> TargetMethods() => Targets();
        private static bool Prepare() => Targets().Any();

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(ref bool __state)
        {
            Patch_RwtWorldLists_Lock.Gate.EnterReadLock();
            __state = true;
        }

        // The caller serialises the list after the read is released, so it gets a copy an edit cannot change under it.
        [HarmonyPostfix]
        private static void Postfix(bool __state, ref object __result)
        {
            if (__state && __result is IList live) __result = Activator.CreateInstance(live.GetType(), live);
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(bool __state, Exception __exception)
        {
            if (__state) Patch_RwtWorldLists_Lock.Gate.ExitReadLock();
            return __exception;
        }
    }

    // A replaced session's thread reads one more packet before it sees its mark; a late save from it would overwrite the new session's.
    [HarmonyPatch]
    internal static class Patch_ServerNetwork_DropFromReplaced
    {
        internal static int Dropped;

        internal static MethodBase Target()
            => Patch_ServerNetwork_SkipUnloggedPeers.Target()?.DeclaringType?.GetNestedTypes(AccessTools.all)
                   .SelectMany(AccessTools.GetDeclaredMethods)
                   .FirstOrDefault(m => m.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(PacketHeader), typeof(byte[]), typeof(ServerClient) }));
        private static bool Prepare() => Target() != null;
        private static MethodBase TargetMethod() => Target();

        [HarmonyPrefix]
        private static bool Prefix(object[] __args)
        {
            ServerClient client = __args?.OfType<ServerClient>().FirstOrDefault();
            if (client == null) return true;
            if (!Patch_ServerNetwork_SkipUnloggedPeers.Leaving(client)) return true;
            Interlocked.Increment(ref Dropped);
            JoinDiagnostics.Record(client.IP, client.GetData<UserFile>()?.Username, "ignored a packet from a session already closing", __args.OfType<PacketHeader>().FirstOrDefault().ToString());
            return false;
        }
    }

    // RWT posts "X has left the server!" when an old session finally closes, often after X has joined again.
    [HarmonyPatch]
    internal static class Patch_PM_Chat_LeftAfterRejoin
    {
        internal const string LeftSuffix = " has left the server!";
        internal static int Skipped;

        private static MethodBase TargetMethod() => AccessTools.Method(RwtPackets.Manager("PM_Chat"), "BroadcastServerNotification");
        private static bool Prepare() => RwtPackets.Manager("PM_Chat") != null && TargetMethod() != null;

        [HarmonyPrefix]
        private static bool Prefix(object[] __args)
        {
            string name = LeftName(__args?.OfType<string>().FirstOrDefault());
            if (name == null || Patch_PM_Transfers_Journal.Live(name) == null) return true;
            Interlocked.Increment(ref Skipped);
            return false;
        }

        internal static string LeftName(string text)
            => text != null && text.Length > LeftSuffix.Length && text.EndsWith(LeftSuffix, StringComparison.Ordinal) ? text.Substring(0, text.Length - LeftSuffix.Length) : null;
    }

    // RWT lets any player take down any listing, and the item comes back to whoever took it down.
    [HarmonyPatch]
    internal static class Patch_PM_Market_OwnRemove
    {
        internal static int Refused;

        private static MethodBase TargetMethod() => AccessTools.Method(Patch_PM_Market_Lock.Manager, "OnRemove");
        private static bool Prepare() => Patch_PM_Market_Lock.Manager != null && TargetMethod() != null;

        [HarmonyPrefix]
        private static bool Prefix(ServerClient __0, object __1)
        {
            try
            {
                UserFile player = __0?.GetData<UserFile>();
                string hash = Traverse.Create(player).Property("Hash").GetValue() as string;
                bool admin = Traverse.Create(player).Property("IsAdmin").GetValue() is true;
                object first = (Traverse.Create(__1).Property("Entries").GetValue() as IList)?.Cast<object>().FirstOrDefault();
                string id = Traverse.Create(first).Property("Identifier").GetValue() as string;
                object entry = Patch_PM_Market_Lock.Entries().FirstOrDefault(e => Traverse.Create(e).Property("Identifier").GetValue() as string == id);
                if (entry == null || admin || Traverse.Create(entry).Property("OwnerHash").GetValue() as string == hash) return true;
                Refused++;
                JoinDiagnostics.Record(__0?.IP, player?.Username, "kept connected: did not take down another player's market listing", id ?? "?");
                AccessTools.Method(AccessTools.TypeByName(typeof(PM_Login).Namespace.Replace("PacketManagers", "Managers") + ".ResponseShortcutManager"), "SendUnavailablePacket")
                           ?.Invoke(null, new object[] { __0 });
                return false;
            }
            catch (Exception ex)
            {
                ServerLog.Warn($"Market: owner check threw ({ex.GetType().Name}) - the listing stays.");
                return false;
            }
        }
    }

    // RWT counts a player's listings by comparing the owner's hash to the player's NAME, so the limit never applies.
    [HarmonyPatch]
    internal static class Patch_PM_Market_Limit
    {
        private static MethodBase TargetMethod() => AccessTools.Method(Patch_PM_Market_Lock.Manager, "CheckIfEnoughEntriesLeft");
        private static bool Prepare() => Patch_PM_Market_Lock.Manager != null && TargetMethod() != null;

        [HarmonyPostfix]
        private static void Postfix(ServerClient __0, ref bool __result)
        {
            try
            {
                string hash = Traverse.Create(__0?.GetData<UserFile>()).Property("Hash").GetValue() as string;
                object max = Traverse.Create(RwtPackets.Action("MarketAction")).Property("MaxEntriesPerPlayer").GetValue();
                if (hash == null || max == null) return;
                __result = Patch_PM_Market_Lock.Entries().Count(e => Traverse.Create(e).Property("OwnerHash").GetValue() as string == hash) < Convert.ToInt32(max);
            }
            catch (Exception ex) { ServerLog.Debug($"Market: listing limit check skipped ({ex.GetType().Name})."); }
        }
    }
    // RWT keeps one reset archive per player and deletes it at the next reset, so a second reset loses the first rollback point.
    [HarmonyPatch]
    internal static class Patch_BackupManager_KeepUserArchives
    {
        internal const int KeepPerPlayer = 5;
        internal static int Kept;

        private static Type Backups => typeof(PM_Login).Assembly.GetType(typeof(PM_Login).Namespace.Replace("PacketManagers", "Managers") + ".BackupManager");
        private static MethodBase TargetMethod() => AccessTools.Method(Backups, "BackupUser");
        private static bool Prepare() => Backups != null && TargetMethod()?.GetParameters().Length == 2 && RwtPackets.Path("BackupUsersPath") != null;

        [HarmonyPrefix]
        private static void Prefix(string __0, bool __1)
        {
            if (__1 || string.IsNullOrEmpty(__0)) return;
            try
            {
                Type users = typeof(PM_Login).Assembly.GetType(typeof(PM_Login).Namespace.Replace("PacketManagers", "Managers") + ".UserManager");
                string hash = Traverse.Create(AccessTools.Method(users, "GetUserFileFromName")?.Invoke(null, new object[] { __0 })).Property("Hash").GetValue() as string;
                string ext = AccessTools.Field(AccessTools.TypeByName("RTShared.Misc.CommonValues"), "CompressedSaveFormat")?.GetValue(null) as string ?? ".zip";
                string dir = RwtPackets.Path("BackupUsersPath");
                string current = Path.Combine(dir, hash + ext);
                if (hash == null || !File.Exists(current)) return;
                string kept = Path.Combine(dir, "kept");
                Directory.CreateDirectory(kept);
                File.Move(current, Path.Combine(kept, hash + " " + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ext), true);
                Kept++;
                foreach (FileInfo old in new DirectoryInfo(kept).GetFiles(hash + " *" + ext).OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(KeepPerPlayer))
                    old.Delete();
                ServerLog.Info($"Backups: kept {__0}'s previous reset archive in Backups/Users/kept (newest {KeepPerPlayer} per player).");
            }
            catch (Exception ex) { ServerLog.Warn($"Backups: keeping {__0}'s previous reset archive failed ({ex.GetType().Name}: {ex.Message})."); }
        }
    }

    // RWT sets a connection's Listener only after the listener's read task has started, so a handshake read first finds it null and drops the login.
    [HarmonyPatch]
    internal static class Patch_PM_Handshake_WaitForListener
    {
        internal const int MaxWaitMs = 2000;
        internal static int Waited;

        internal static MethodBase Target() => AccessTools.Method(typeof(PM_Login).Assembly.GetType(typeof(PM_Login).Namespace + ".PM_Handshake"), "CheckHandshake");
        private static bool Prepare() => Target() != null;
        private static MethodBase TargetMethod() => Target();

        [HarmonyPrefix]
        internal static void Prefix(object[] __args)
        {
            ServerClient c = __args?.OfType<ServerClient>().FirstOrDefault();
            if (c == null || c.Listener != null) return;
            Interlocked.Increment(ref Waited);
            SpinWait.SpinUntil(() => c.Listener != null, MaxWaitMs);
        }
    }
}
#endif
