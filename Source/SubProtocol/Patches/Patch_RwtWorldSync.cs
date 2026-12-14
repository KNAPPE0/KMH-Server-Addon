#if RWT_RT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using KMHServerAddon.Diagnostics;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.SubProtocol.Patches
{
    internal static class RwtPackets
    {
        internal static Type Manager(string name) => typeof(PM_Login).Assembly.GetType(typeof(PM_Login).Namespace + "." + name);

        internal static Func<byte[], object> Decoder(string packetType)
        {
            Type t = AccessTools.TypeByName(packetType);
            MethodInfo g = t == null ? null : AccessTools.GetDeclaredMethods(AccessTools.TypeByName("RTShared.Misc.Serializer") ?? typeof(object))
                                                         .FirstOrDefault(m => m.Name == "ConvertBytesToObject" && m.IsGenericMethodDefinition)?.MakeGenericMethod(t);
            if (g == null) return null;
            bool flag = g.GetParameters().Length == 2;
            return bytes =>
            {
                try { return bytes == null ? null : g.Invoke(null, flag ? new object[] { bytes, true } : new object[] { bytes }); }
                catch (Exception) { return null; }
            };
        }

        internal static object Action(string name) => Traverse.Create(AccessTools.Property(typeof(Master), "ActionConfigs")?.GetValue(null)).Property(name).GetValue();

        internal static string User(ServerClient c) => c?.GetData<UserFile>()?.Username;

        internal static string Path(string masterProperty) => AccessTools.Property(typeof(Master), masterProperty)?.GetValue(null) as string;

        internal static string Ext => AccessTools.Field(AccessTools.TypeByName("RTShared.Misc.CommonValues"), "DefaultSaveFormat")?.GetValue(null) as string ?? ".json";
    }

    // RWT drops any world-object packet inside its 250 ms cooldown without a word, so the second of two quest sites made
    // together never reaches the server. A per-player budget replaces it; a server with world-object sync off stays off.
    [HarmonyPatch]
    internal static class Patch_PM_WorldObject_Budget
    {
        internal const int Burst = 30, WindowSeconds = 10;
        private static readonly object _lock = new object();
        private static readonly Util.KmhRateWindow _window = new Util.KmhRateWindow();
        private static Func<byte[], object> _decode;
        private static MethodInfo _add, _remove, _bulk;
        internal static int Dropped;

        private static bool Prepare()
        {
            Type m = RwtPackets.Manager("PM_WorldObject");
            if (m == null) return false;
            _decode = RwtPackets.Decoder("RTNetwork.Packets.PKT_WorldObject");
            _add = AccessTools.Method(m, "AddWorldObject");
            _remove = AccessTools.Method(m, "RemoveWorldObject");
            _bulk = AccessTools.Method(m, "AddAllWorldObjects");
            return _decode != null && _add?.GetParameters().Length == 3 && _remove?.GetParameters().Length == 2 && _bulk != null;
        }

        private static MethodBase TargetMethod() => AccessTools.Method(RwtPackets.Manager("PM_WorldObject"), "Receive");

        [HarmonyPrefix]
        private static bool Prefix(ServerClient __0, byte[] __1)
        {
            try
            {
                if (!(Traverse.Create(RwtPackets.Action("WorldObjectAction")).Property("IsEnabled").GetValue() is true)) return true;
                string user = RwtPackets.User(__0);
                if (user == null) return true;
                bool allowed;
                lock (_lock) allowed = _window.Allow(user, DateTime.UtcNow.Ticks, Burst, WindowSeconds);
                if (!allowed)
                {
                    Dropped++;
                    JoinDiagnostics.Record(__0.IP, user, "dropped a map object update over the per-player budget", $"{Burst} per {WindowSeconds}s");
                    return false;
                }
                object packet = _decode(__1);
                if (packet == null) return true;
                string step = Traverse.Create(packet).Property("CurrentStepMode").GetValue()?.ToString();
                object file = Traverse.Create(packet).Property("WorldObject").GetValue();
                if (step == "Add") _add.Invoke(null, new[] { __0, packet, file });
                else if (step == "Remove") _remove.Invoke(null, new[] { __0, packet });
                else if (step == "Bulk") _bulk.Invoke(null, new[] { __0, packet });
                else return true;
                return false;
            }
            catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
        }

        internal static void ResetForTest() { lock (_lock) _window.Clear(); Dropped = 0; }
    }

    // The record's owner is whoever sent it, not whatever name the packet carries.
    [HarmonyPatch]
    internal static class Patch_PM_WorldObject_StampOwner
    {
        private static MethodBase TargetMethod() => AccessTools.Method(RwtPackets.Manager("PM_WorldObject"), "AddWorldObject");
        private static bool Prepare() => TargetMethod()?.GetParameters().Length == 3;

        [HarmonyPrefix]
        private static void Prefix(ServerClient __0, object __2)
        {
            string user = RwtPackets.User(__0);
            if (user != null && __2 != null) Traverse.Create(__2).Property("Owner").SetValue(user);
        }
    }

    // RWT never deletes a quest-site record: a player reset, a restored save or a lost Remove leaves one, and every login
    // then gives every player a lootable copy. Records are moved aside, never deleted.
    internal static class KmhRwtGhosts
    {
        internal const string RemovedFolder = "removed";

        internal sealed class Record
        {
            public string File;
            public int Tile;
            public int Layer;
            public string Owner = "";
        }

        internal static string Folder => RwtPackets.Path("WorldObjectsPath");

        // Quest-site records (Type 1) only; settlement records are the world's own.
        internal static List<Record> Sites(string folder)
        {
            var list = new List<Record>();
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return list;
            foreach (string f in Directory.GetFiles(folder, "*" + RwtPackets.Ext))
            {
                try
                {
                    JObject o = JObject.Parse(File.ReadAllText(f));
                    JToken type = o["Type"];
                    bool site = type != null && (type.Type == JTokenType.Integer ? (int)type == 1 : string.Equals((string)type, "Site", StringComparison.OrdinalIgnoreCase));
                    if (site) list.Add(new Record { File = f, Tile = (int?)o["Tile"] ?? int.MinValue, Layer = (int?)o["Layer"] ?? 0, Owner = (string)o["Owner"] ?? "" });
                }
                catch (Exception) { }
            }
            return list;
        }

        internal static int MoveAside(IEnumerable<Record> records, string folder, string batch)
        {
            string dest = System.IO.Path.Combine(folder, RemovedFolder, batch);
            int moved = 0;
            Patch_RwtWorldLists_Lock.Gate.EnterWriteLock();
            try
            {
                foreach (Record r in records)
                {
                    if (!File.Exists(r.File)) continue;
                    Directory.CreateDirectory(dest);
                    File.Move(r.File, System.IO.Path.Combine(dest, System.IO.Path.GetFileName(r.File)), true);
                    moved++;
                }
            }
            finally { Patch_RwtWorldLists_Lock.Gate.ExitWriteLock(); }
            return moved;
        }

        internal static string Batch(string what) => what + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");

        internal static void Command(string[] args, Action<string> reply)
        {
            string folder = Folder;
            List<Record> sites = Sites(folder);
            string sub = args.Length > 1 ? args[1].ToLowerInvariant() : "";
            if (sub != "purge")
            {
                reply($"=== Quest-site records: {sites.Count} (each is its owner's quest site; other players see a marker, never a copy) ===");
                foreach (var g in sites.GroupBy(s => s.Owner.Length > 0 ? s.Owner : "(no owner)").OrderByDescending(g => g.Count()))
                    reply($"  {g.Key}: {g.Count()} - tiles {string.Join(", ", g.Select(s => s.Tile).OrderBy(t => t).Take(12))}{(g.Count() > 12 ? ", ..." : "")}");
                reply("Nothing changed. 'kmh ghosts purge <player|all> confirm' moves them to WorldObjects/removed; the owners keep their own sites.");
                return;
            }
            string who = args.Length > 2 ? args[2] : null;
            bool confirmed = args.Length > 3 && string.Equals(args[3], "confirm", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(who) || !confirmed)
            {
                reply("Usage: kmh ghosts purge <player|all> confirm");
                return;
            }
            List<Record> pick = who.Equals("all", StringComparison.OrdinalIgnoreCase) ? sites : sites.Where(s => s.Owner == who).ToList();
            string batch = Batch("purge");
            int moved = MoveAside(pick, folder, batch);
            ServerLog.Info($"[ghosts] moved {moved} quest-site record(s) of {who} to WorldObjects/{RemovedFolder}/{batch}.");
            reply($"Moved {moved} quest-site record(s) to WorldObjects/{RemovedFolder}/{batch}. Other players' copies go at their next login; move a file back to restore it.");
        }
    }

    // A reset player's colony and sites are gone; their quest-site records stayed and kept handing out copies.
    [HarmonyPatch]
    internal static class Patch_PM_Saves_ResetDropsSiteRecords
    {
        internal static int Moved;

        private static MethodBase TargetMethod() => AccessTools.Method(RwtPackets.Manager("PM_Saves"), "ResetPlayerData");
        private static bool Prepare() => TargetMethod() != null && KmhRwtGhosts.Folder != null;

        [HarmonyPostfix]
        private static void Postfix(string __1)
        {
            try
            {
                if (string.IsNullOrEmpty(__1)) return;
                string folder = KmhRwtGhosts.Folder;
                int n = KmhRwtGhosts.MoveAside(KmhRwtGhosts.Sites(folder).Where(s => s.Owner == __1), folder, KmhRwtGhosts.Batch("reset-" + string.Concat(__1.Where(char.IsLetterOrDigit).Take(32))));
                Moved += n;
                if (n > 0) ServerLog.Info($"[ghosts] reset of {__1}: moved {n} quest-site record(s) to WorldObjects/{KmhRwtGhosts.RemovedFolder}.");
            }
            catch (Exception ex) { ServerLog.Warn($"[ghosts] moving {__1}'s quest-site records after the reset failed: {ex.Message}"); }
        }
    }

    // RWT lets any player delete any map-object record; clearing another player's quest-site copy deleted the owner's record.
    [HarmonyPatch]
    internal static class Patch_PM_WorldObject_SiteOwner
    {
        internal static int Kept;

        private static MethodBase TargetMethod() => AccessTools.Method(RwtPackets.Manager("PM_WorldObject"), "RemoveWorldObject");
        private static bool Prepare() => TargetMethod() != null && RwtPackets.Path("WorldObjectsPath") != null;

        [HarmonyPrefix]
        private static bool Prefix(ServerClient __0, object __1)
        {
            try
            {
                string user = RwtPackets.User(__0);
                int? tile = Traverse.Create(Traverse.Create(__1).Property("WorldObject").GetValue()).Property("Tile").GetValue() as int?;
                if (user == null || tile == null) return true;
                string owner = SiteOwnerAt(tile.Value);
                if (owner == null || owner == user) return true;
                Kept++;
                JoinDiagnostics.Record(__0.IP, user, "kept connected: did not remove another player's quest site", $"tile {tile}, owner {owner}");
                return false;
            }
            catch (Exception ex)
            {
                ServerLog.Debug($"World objects: owner check skipped ({ex.GetType().Name}).");
                return true;
            }
        }

        // The record's owner when it is a quest site some player added; null for settlements and records with no owner.
        internal static string SiteOwnerAt(int tile)
        {
            string path = System.IO.Path.Combine(RwtPackets.Path("WorldObjectsPath") ?? "", tile + RwtPackets.Ext);
            if (!File.Exists(path)) return null;
            JObject o = JObject.Parse(File.ReadAllText(path));
            JToken type = o["Type"];
            bool site = type != null && (type.Type == JTokenType.Integer ? (int)type == 1 : string.Equals((string)type, "Site", StringComparison.OrdinalIgnoreCase));
            string owner = (string)o["Owner"];
            return site && !string.IsNullOrEmpty(owner) ? owner : null;
        }
    }

    // A worker put on or taken off an RWT site inside the site cooldown is refused after the client already moved the pawn,
    // which loses or duplicates it; RWT also lets anyone write any site's worker.
    [HarmonyPatch]
    internal static class Patch_PM_Sites_Workers
    {
        private static Func<byte[], object> _decode;
        private static MethodInfo _manage, _retrieve, _fileAt;
        internal static int Refused;

        private static bool Prepare()
        {
            Type m = RwtPackets.Manager("PM_Sites");
            if (m == null) return false;
            _decode = RwtPackets.Decoder("RTNetwork.Packets.PKT_Site");
            _manage = AccessTools.Method(m, "ManageWorker");
            _retrieve = AccessTools.Method(m, "RetrieveWorker");
            _fileAt = AccessTools.Method(m, "GetSiteFileFromTile");
            return _decode != null && _manage != null && _retrieve != null && _fileAt != null;
        }

        private static MethodBase TargetMethod() => AccessTools.Method(RwtPackets.Manager("PM_Sites"), "Receive");

        [HarmonyPrefix]
        private static bool Prefix(ServerClient __0, byte[] __1)
        {
            try
            {
                object packet = _decode(__1);
                string step = Traverse.Create(packet).Property("StepMode").GetValue()?.ToString();
                if (step != "Worker" && step != "RetrieveWorker") return true;
                int? tile = Traverse.Create(Traverse.Create(packet).Property("File").GetValue()).Property("Tile").GetValue() as int?;
                string user = RwtPackets.User(__0);
                string owner = tile == null ? null : Traverse.Create(_fileAt.Invoke(null, new object[] { tile.Value })).Property("Username").GetValue() as string;
                if (user == null || owner == null || owner != user)
                {
                    Refused++;
                    JoinDiagnostics.Record(__0?.IP, user, "kept connected: did not change a worker on a site that is not theirs", $"tile {tile?.ToString() ?? "?"}");
                    return false;
                }
                (step == "Worker" ? _manage : _retrieve).Invoke(null, new[] { __0, packet });
                return false;
            }
            catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
        }
    }

    // RWT writes map uploads in place, so a stop or full disk mid-write leaves a cut-off map that every raid then loads.
    [HarmonyPatch]
    internal static class Patch_PM_Map_AtomicWrite
    {
        private static readonly MethodInfo Write = AccessTools.Method(typeof(File), nameof(File.WriteAllBytes), new[] { typeof(string), typeof(byte[]) });
        private static readonly MethodInfo Atomic = AccessTools.Method(typeof(Maintenance.KmhPlayerSaves), nameof(Maintenance.KmhPlayerSaves.WriteAtomically));
        internal static int Replaced;

        private static MethodBase TargetMethod() => AccessTools.Method(RwtPackets.Manager("PM_Map"), "SaveUserMap");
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

    // RWT keeps a removed colony's map, so a raid on the next colony built on that tile loads the previous owner's base.
    [HarmonyPatch]
    internal static class Patch_PM_Settlements_StaleMap
    {
        internal static int Moved;

        private static MethodBase TargetMethod() => AccessTools.Method(typeof(PM_Settlements), "RemoveSettlement");
        private static bool Prepare() => TargetMethod() != null && RwtPackets.Path("MapsPath") != null;

        [HarmonyPostfix]
        private static void Postfix(object __1)
        {
            try
            {
                int? tile = Patch_PM_Settlements_StaleRemoval.TileOf(__1);
                if (tile == null || Patch_PM_Settlements_OwnReAdd.OwnerOf(tile.Value) != null) return;
                string maps = RwtPackets.Path("MapsPath");
                string map = System.IO.Path.Combine(maps, tile + RwtPackets.Ext);
                if (!File.Exists(map)) return;
                string kept = System.IO.Path.Combine(maps, "removed");
                Directory.CreateDirectory(kept);
                File.Move(map, System.IO.Path.Combine(kept, tile + RwtPackets.Ext), true);
                Moved++;
                ServerLog.Info($"Maps: the colony at tile {tile} was removed; its map moved to Maps/removed so no later raid loads it.");
            }
            catch (Exception ex) { ServerLog.Warn($"Maps: moving a removed colony's map failed ({ex.GetType().Name}: {ex.Message})."); }
        }
    }
}
#endif
