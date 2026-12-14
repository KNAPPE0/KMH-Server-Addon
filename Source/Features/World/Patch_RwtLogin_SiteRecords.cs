#if RWT_RT
using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using KMHServerAddon.SubProtocol.Patches;

namespace KMHServerAddon.Features.World
{
    // RWT hands every login an enterable, lootable copy of every player's site record. A login now gets only its own
    // player's, so finishing one still reports its end; the others reach it as quest-site markers.
    [HarmonyPatch]
    internal static class Patch_RwtLogin_ForPlayer
    {
        [ThreadStatic] internal static string For;

        // Beside the packet managers, under the server's own root namespace.
        internal static MethodBase Target()
        {
            string ns = typeof(PM_Login).Namespace ?? "";
            string root = ns.Contains('.') ? ns.Substring(0, ns.LastIndexOf('.')) : ns;
            Type t = typeof(PM_Login).Assembly.GetType(root + ".Managers.GlobalDataManager");
            return t == null ? null : AccessTools.Method(t, "SendServerGlobalData");
        }

        private static bool Prepare() => Target() != null && Patch_RwtLogin_SiteRecords.Target() != null;
        private static MethodBase TargetMethod() => Target();

        [HarmonyPrefix]
        private static void Prefix(ServerClient __0) => For = RwtPackets.User(__0) ?? "";

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception)
        {
            For = null;
            return __exception;
        }
    }

    [HarmonyPatch]
    internal static class Patch_RwtLogin_SiteRecords
    {
        internal static int Left;

        internal static MethodBase Target() => AccessTools.DeclaredMethod(RwtPackets.Manager("PM_WorldObject"), "GetAllWorldObjects");

        private static bool Prepare() => Target() != null && Patch_RwtLogin_ForPlayer.Target() != null;
        private static MethodBase TargetMethod() => Target();

        // After the read lock's copy; the list is the login's own either way.
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(object __result)
        {
            string user = Patch_RwtLogin_ForPlayer.For;
            if (user != null && __result is IList list) Left += KeepOwn(list, user);
        }

        internal static int KeepOwn(IList list, string user)
        {
            int left = 0;
            for (int i = list.Count - 1; i >= 0; i--)
                if (SiteOwner(list[i], out string owner) && owner != user) { list.RemoveAt(i); left++; }
            return left;
        }

        // Type 1 (Site); settlements are the world's own and stay.
        internal static bool SiteOwner(object record, out string owner)
        {
            owner = null;
            if (record == null) return false;
            Traverse t = Traverse.Create(record);
            object type = t.Property("Type").GetValue();
            bool site = type is Enum || type is int ? Convert.ToInt32(type) == 1 : string.Equals(type?.ToString(), "Site", StringComparison.OrdinalIgnoreCase);
            if (!site) return false;
            owner = t.Property("Owner").GetValue() as string ?? "";
            return true;
        }
    }
}
#endif
