using KMHServerAddon.Persistence;
using Newtonsoft.Json;

namespace KMHServerAddon.Features.Reputation
{
    internal sealed class ReputationConfig
    {
        public int SchemaVersion { get; set; } = 1;

        public int CompletedWeight        { get; set; } =  1;
        public int ProofRejectedWeight    { get; set; } = -2;
        public int AbandonedWeight        { get; set; } = -5;
        public int RejectedAsPosterWeight { get; set; } = -1;

        public int TrustedScore     { get; set; } = 20;
        public int UnreliableBelow  { get; set; } = 0;

        // A weight is points per quest, so a hand-edited billion would wrap a player's score across the trust tiers.
        internal const int MaxWeight = 1000;

        private static ReputationConfig _current;
        public static ReputationConfig Current => _current ?? (_current = LoadOrDefault());
        public static void Reload() { _current = null; }

        public static ReputationConfig LoadOrDefault()
            => Clamped(JsonFileStore.TryLoad(KmhDataPaths.ReputationConfigFile, out ReputationConfig loaded) && loaded != null
                    ? loaded : new ReputationConfig());

        private static ReputationConfig Clamped(ReputationConfig cfg)
        {
            cfg.CompletedWeight        = Util.KmhSafe.Clamp(cfg.CompletedWeight, -MaxWeight, MaxWeight);
            cfg.ProofRejectedWeight    = Util.KmhSafe.Clamp(cfg.ProofRejectedWeight, -MaxWeight, MaxWeight);
            cfg.AbandonedWeight        = Util.KmhSafe.Clamp(cfg.AbandonedWeight, -MaxWeight, MaxWeight);
            cfg.RejectedAsPosterWeight = Util.KmhSafe.Clamp(cfg.RejectedAsPosterWeight, -MaxWeight, MaxWeight);
            if (cfg.UnreliableBelow > cfg.TrustedScore) cfg.UnreliableBelow = cfg.TrustedScore;
            return cfg;
        }

        internal static ReputationConfig ApplyForTest(ReputationConfig cfg)
        {
            ReputationConfig was = _current;
            _current = cfg == null ? null : Clamped(cfg);
            return was;
        }

        public static void EnsureGenerated() => JsonFileStore.SaveIfMissing(KmhDataPaths.ReputationConfigFile, () => new ReputationConfig());
    }
}
