using System;
using System.Reflection;
using HarmonyLib;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.Features.World
{
    // RWT would store a map object put on another player's quest site and hand every player a lootable copy of it, the
    // owner too. Current clients never send one; whoever does stays connected and the object stays on their own map.
    [HarmonyPatch]
    internal static class Patch_PM_WorldObject_QuestTiles
    {
        internal static int Refused;

        internal static MethodBase Target()
        {
            Type manager = SubProtocol.Patches.Patch_PM_WorldObject_Steps.Manager;
            return manager == null ? null : AccessTools.Method(manager, "AddWorldObject");
        }

        private static bool Prepare() => Target() != null;
        private static MethodBase TargetMethod() => Target();

        [HarmonyPrefix]
        private static bool Prefix(object[] __args) => Allows(__args?.Length > 0 ? __args[0] as ServerClient : null, __args?.Length > 2 ? __args[2] : null);

        internal static bool Allows(ServerClient client, object record)
        {
            int? tile, layer;
            try
            {
                tile = Traverse.Create(record).Property("Tile").GetValue() as int?;
                object l = Traverse.Create(record).Property("Layer").GetValue();
                layer = l == null ? QuestSiteStore.SurfaceLayer : Convert.ToInt32(l);
            }
            catch (Exception) { return true; }
            if (tile == null) return true;
            string owner = QuestSiteStore.ReservedBy(tile.Value, layer.Value);
            string user = client?.GetData<UserFile>()?.Username;
            if (owner == null || owner == user) return true;
            Refused++;
            try { SubProtocol.Patches.JoinDiagnostics.Record(client?.IP, user, "kept connected: did not store a map object on another player's quest site", $"tile {layer}:{tile}"); }
            catch (Exception ex) { ServerLog.Debug($"Quest sites: refused map object not recorded ({ex.GetType().Name})."); }
            return false;
        }
    }
}
