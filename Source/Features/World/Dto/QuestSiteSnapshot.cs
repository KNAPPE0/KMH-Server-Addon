using System.Collections.Generic;
using Newtonsoft.Json;

namespace KMHServerAddon.Features.World.Dto
{
    // Whose quest site holds which tile, and nothing else: no objective, reward, map or colonist ever leaves the owner's game.
    public class QuestSiteEntry
    {
        [JsonProperty("owner")] public string Owner { get; set; } = "";
        [JsonProperty("layer")] public int LayerId { get; set; } = 0;
        [JsonProperty("tile")]  public int TileId  { get; set; } = -1;
    }

    public class QuestSiteSnapshot
    {
        [JsonProperty("revision")] public long Revision { get; set; } = 0;
        [JsonProperty("sites")]    public List<QuestSiteEntry> Sites { get; set; } = new List<QuestSiteEntry>();
    }

    public class QuestSiteRecord
    {
        [JsonProperty("owner")] public string Owner { get; set; } = "";
        [JsonProperty("layer")] public int LayerId { get; set; } = 0;
        [JsonProperty("tile")]  public int TileId  { get; set; } = -1;
        // The owner's last list that still held it; a record nobody has refreshed for a month is dropped.
        [JsonProperty("seen_utc_ticks")] public long SeenUtcTicks { get; set; } = 0;
    }

    public class QuestSiteState
    {
        [JsonProperty("schema")] public int SchemaVersion { get; set; } = 1;
        [JsonProperty("sites")]  public List<QuestSiteRecord> Sites { get; set; } = new List<QuestSiteRecord>();
        // RimWorld Together records already adopted, as owner|layer:tile: one its owner ended since is not adopted again.
        [JsonProperty("rwt_adopted")] public List<string> RwtAdopted { get; set; } = new List<string>();
        // Set when an unreadable file took that ledger with it: adopting again would bring back records long ended.
        [JsonProperty("rwt_adoption_stopped")] public bool RwtAdoptionStopped { get; set; }
    }
}
