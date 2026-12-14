using System;
using HarmonyLib;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.Features.Sites
{
    // RWT deleting a save (the player's Reset Save or an admin resetplayer) deletes its colonists, so none keeps a site row.
    [HarmonyPatch(typeof(PM_Saves), nameof(PM_Saves.ResetPlayerData))]
    internal static class Patch_PM_Saves_ResetPlayerData
    {
        [HarmonyPostfix]
        internal static void Postfix(string username)
        {
            try
            {
                // The reset save held the quests too.
                if (World.QuestSiteStore.DropOwner(username) > 0) { World.QuestSiteStore.SaveToDisk(); World.QuestSiteHandler.BroadcastSnapshot(); }
                int sites = SiteStore.RemoveWorkerEverywhere(username);
                if (sites == 0) return;
                SiteHandler.BroadcastSnapshot();
                ServerLog.Info($"Sites: RimWorld Together reset {username}'s save, so their colonists left {sites} site(s).");
            }
            catch (Exception ex) { ServerLog.Error("Sites: taking a reset save's colonists off their sites threw", ex); }
        }
    }
}
