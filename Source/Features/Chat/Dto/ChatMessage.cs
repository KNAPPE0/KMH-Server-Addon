using Newtonsoft.Json;

namespace KMHServerAddon.Features.Chat.Dto
{
    // Field names must stay byte-identical with the client DTO in KMH-Patch.
    public sealed class ChatMessage
    {
        [JsonProperty("id")]             public long   Id           { get; set; }
        [JsonProperty("channel")]        public string Channel      { get; set; } = "";
        [JsonProperty("from")]           public string FromUsername { get; set; } = "";
        [JsonProperty("body")]           public string Body         { get; set; } = "";
        [JsonProperty("sent_utc_ticks")] public long   SentUtcTicks { get; set; }
        [JsonProperty("origin")]         public string Origin       { get; set; } = "ingame";   // ingame | discord
        // Absent on older history, which then reads as unverified - the safe direction.
        [JsonProperty("verified")]       public bool   SenderVerified { get; set; }
        // A session Global verified as a Colony Nexus developer; clients show it only on official servers.
        [JsonProperty("dev")]            public bool   SenderDeveloper { get; set; }

        // Server-vetted, but the client still waits for a click, because fetching reveals the player's IP to that host.
        [JsonProperty("image")]          public string ImageUrl      { get; set; } = "";
        [JsonProperty("is_video")]       public bool   IsVideo       { get; set; }

        // An id rather than bytes, so chat history stays text; ImageUrl remains the fallback for older clients.
        [JsonProperty("media_id")]       public string MediaId       { get; set; } = "";
        [JsonProperty("media_ref")]      public string MediaRef      { get; set; } = "";
    }
}
