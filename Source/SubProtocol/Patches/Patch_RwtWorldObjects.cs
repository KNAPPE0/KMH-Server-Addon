using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.SubProtocol.Patches
{
    // RWT keys map-object records by tile alone and drops the player for adding a held tile or removing a missing one;
    // both follow from records it never cleans up, a dropped packet or a restored save, not from cheating.
    [HarmonyPatch]
    internal static class Patch_PM_WorldObject_Steps
    {
        [ThreadStatic] internal static string Step;
        [ThreadStatic] internal static int? Tile;

        internal static Type Manager => typeof(PM_Login).Assembly.GetType(typeof(PM_Login).Namespace + ".PM_WorldObject");

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (string name in new[] { "AddWorldObject", "RemoveWorldObject" })
            {
                MethodBase m = Manager == null ? null : AccessTools.Method(Manager, name);
                if (m != null) yield return m;
            }
        }

        private static bool Prepare() => Patch_ResponseShortcut_NoWorldObjectKick.Target() != null && Manager != null && AccessTools.Method(Manager, "AddWorldObject") != null;

        [HarmonyPrefix]
        private static void Enter(MethodBase __originalMethod, object[] __args)
        {
            Step = __originalMethod.Name;
            Tile = TileOf(__originalMethod.Name, __args);
        }

        [HarmonyFinalizer]
        private static Exception Leave(Exception __exception)
        {
            Step = null;
            Tile = null;
            return __exception;
        }

        // By name: the record's type and the packet's shape differ between the RWT this compiles against and production.
        internal static int? TileOf(string step, object[] args)
        {
            try
            {
                object file = step == "AddWorldObject" ? (args?.Length > 2 ? args[2] : null)
                            : Traverse.Create(args?.Length > 1 ? args[1] : null).Property("WorldObject").GetValue();
                return Traverse.Create(file).Property("Tile").GetValue() as int?;
            }
            catch (Exception) { return null; }
        }
    }

    [HarmonyPatch]
    internal static class Patch_ResponseShortcut_NoWorldObjectKick
    {
        internal static int Kept;

        internal static MethodBase Target()
            => AccessTools.Method(AccessTools.TypeByName(typeof(PM_Login).Namespace?.Replace("PacketManagers", "Managers") + ".ResponseShortcutManager"), "SendIllegalPacket");

        private static bool Prepare() => Target() != null;
        private static MethodBase TargetMethod() => Target();

        [HarmonyPrefix]
        private static bool Prefix(ServerClient __0)
        {
            string step = Patch_PM_WorldObject_Steps.Step;
            if (step == null) return true;
            Kept++;
            try
            {
                JoinDiagnostics.Record(__0?.IP, __0?.GetData<UserFile>()?.Username,
                    step == "AddWorldObject" ? "kept connected: a map object was added on a tile that already has one" : "kept connected: removed a map object this server no longer has",
                    $"tile {Patch_PM_WorldObject_Steps.Tile?.ToString() ?? "?"}");
            }
            catch (Exception ex) { ServerLog.Debug($"World objects: kept connection not recorded ({ex.GetType().Name})."); }
            return false;
        }
    }
}
