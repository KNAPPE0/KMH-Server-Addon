using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Persistence;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Maintenance
{
    // A generated settings file keeps the defaults of its day for ever. A limit that was only ever the old default moves to the new
    // one, once; anything an owner set stays. Rules that take something from players are never switched on here, only for new servers.
    internal static class KmhDefaultsUpgrade
    {
        internal const int Schema = 2;

        internal readonly struct Change
        {
            public readonly string File, Key; public readonly double Old, New;
            public Change(string file, string key, double old, double now) { File = file; Key = key; Old = old; New = now; }
        }

        internal static readonly Change[] Changes =
        {
            new Change(KmhDataPaths.EconomyConfigFile, "Treasury.MaxItemDepositQtyPerTx",      5_000,   25_000),
            new Change(KmhDataPaths.EconomyConfigFile, "AntiCheat.DailyDepositLimit",          200_000, 500_000),
            new Change(KmhDataPaths.EconomyConfigFile, "AntiCheat.NewPlayerDailyDepositLimit", 25_000,  100_000),
            new Change(KmhDataPaths.EconomyConfigFile, "AntiCheat.NewPlayerHours",             10,      5),
            new Change(KmhDataPaths.EconomyConfigFile, "Marketplace.MaxUnitPrice",             100_000, 2_000_000),
            new Change(KmhDataPaths.EconomyConfigFile, "Auctions.MaxOpenPerUser",              5,       10),
            new Change(KmhDataPaths.EconomyConfigFile, "Auctions.MaxDurationHours",            72,      168),
            new Change(KmhDataPaths.QuestsConfigFile,  "AutoVerifyMaxBountySilver",            250,     1_000),
            new Change(KmhDataPaths.FrontierConfigFile, "MinMinutesBetweenActions",            90,      45),
            new Change(KmhDataPaths.FrontierConfigFile, "TargetCooldownMinutes",               720,     360),
        };

        internal static List<string> Run(Change[] changes = null)
        {
            var done = new List<string>();
            foreach (IGrouping<string, Change> file in (changes ?? Changes).GroupBy(c => c.File))
            {
                if (!File.Exists(file.Key)) continue;
                try
                {
                    JObject o = JObject.Parse(File.ReadAllText(file.Key));
                    if ((o["SchemaVersion"]?.Type == JTokenType.Integer ? (int)o["SchemaVersion"] : 1) >= Schema) continue;
                    foreach (Change c in file)
                        if (o.SelectToken(c.Key) is JValue v && (v.Type == JTokenType.Integer || v.Type == JTokenType.Float) && (double)v == c.Old)
                        {
                            v.Value = c.New == Math.Floor(c.New) ? (object)(long)c.New : c.New;
                            done.Add($"{Path.GetFileName(file.Key)} {c.Key}: {c.Old:#,0.##} -> {c.New:#,0.##}");
                        }
                    o["SchemaVersion"] = Schema;
                    JsonFileStore.Save(file.Key, o);
                }
                catch (Exception ex) { ServerLog.Warn($"Settings: {Path.GetFileName(file.Key)} keeps its values ({Util.KmhJsonText.SafeError(ex)})."); }
            }
            return done;
        }

        internal static void RunAtBoot()
        {
            List<string> done = Run();
            if (done.Count == 0) return;
            ServerLog.Warn("Settings: these were still the old defaults and now have the new ones. Set any of them back and it stays that way.");
            foreach (string line in done) ServerLog.Info("Settings:   " + line);
            ServerLog.Info("Settings: new servers also clear a player's vault when they start a new colony (Economy.json ResetEconomyOnNewSave) and refuse listings under 25% of an item's value; yours keep what they had.");
        }
    }
}
