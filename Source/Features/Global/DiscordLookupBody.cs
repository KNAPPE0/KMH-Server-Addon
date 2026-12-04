using Newtonsoft.Json;

namespace KMHServerAddon.Features.Global
{
    // Field order must match Global's discord-lookup request Canonical(), or the signature verifies nothing.
    internal sealed class DiscordLookupBody
    {
        public const string Path = "/api/v1/server/discord-link";

        [JsonProperty("server_id")]        public string ServerId { get; set; } = "";
        [JsonProperty("issued_at")]        public long   IssuedAtUnix { get; set; }
        [JsonProperty("nonce")]            public string Nonce { get; set; } = "";
        [JsonProperty("generation")]       public int    Generation { get; set; } = 1;
        [JsonProperty("player_global_id")] public string PlayerGlobalId { get; set; } = "";
        [JsonProperty("signature")]        public string Signature { get; set; } = "";

        public byte[] Canonical() => KmhCanonicalPayload.For(KmhSigningDomains.DiscordLookup)
            .Add(ServerId)
            .Add(IssuedAtUnix)
            .Add(Nonce)
            .Add(Generation)
            .Add(PlayerGlobalId)
            .Build();
    }
}
