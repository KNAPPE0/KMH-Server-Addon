using KMHServerAddon.Persistence;
using KMHServerAddon.Util;

namespace KMHServerAddon.Features.Quests
{
    internal sealed class QuestsConfig
    {
        public int SchemaVersion       { get; set; } = Maintenance.KmhDefaultsUpgrade.Schema;

        public int MaxOpenPerUser      { get; set; } = 10;
        public int MaxTitleLength      { get; set; } = 80;
        public int MaxDescriptionLength { get; set; } = 1024;
        public int MaxBountyItems      { get; set; } = 20;

        // The verify report is client-tracked, so a claim younger than this cannot complete and macros gain nothing.
        public int AutoVerifyMinClaimSeconds { get; set; } = 120;
        public bool AutoVerifyRequiresPosterReview { get; set; } = false;
        // The verify report is the claimer's word, so only a silver-only bounty up to this pays on it.
        public int AutoVerifyMaxBountySilver { get; set; } = 1_000;
        // An unreviewed submission reopens unpaid after this, so escrow is never held for ever; 0 = wait indefinitely.
        public int ReviewTimeoutHours { get; set; } = 72;
        // A claim with nothing submitted reopens as an abandon after this, so nobody sits on a bounty; 0 = never.
        public int ClaimTimeoutHours { get; set; } = 72;

        private static QuestsConfig _current;
        public static QuestsConfig Current => _current ?? (_current = LoadOrDefault());
        public static void Reload() { _current = null; }

        // The open-quest cap is enforced across an escrow that releases the lock, so the race needs it set in memory.
        internal static QuestsConfig ApplyForTest(QuestsConfig cfg) { QuestsConfig prev = _current; _current = cfg; return prev; }

        public static QuestsConfig LoadOrDefault()
        {
            QuestsConfig cfg =
                JsonFileStore.TryLoad(KmhDataPaths.QuestsConfigFile, out QuestsConfig loaded) && loaded != null
                    ? loaded : new QuestsConfig();
            cfg.MaxOpenPerUser      = KmhSafe.Clamp(cfg.MaxOpenPerUser, 1, 1000);
            cfg.MaxTitleLength      = KmhSafe.Clamp(cfg.MaxTitleLength, 8, 200);
            cfg.MaxDescriptionLength = KmhSafe.Clamp(cfg.MaxDescriptionLength, 16, 8000);
            cfg.MaxBountyItems      = KmhSafe.Clamp(cfg.MaxBountyItems, 1, 200);
            cfg.AutoVerifyMinClaimSeconds = KmhSafe.Clamp(cfg.AutoVerifyMinClaimSeconds, 0, 3600);
            cfg.AutoVerifyMaxBountySilver = KmhSafe.Clamp(cfg.AutoVerifyMaxBountySilver, 0, 10_000_000);
            cfg.ReviewTimeoutHours        = KmhSafe.Clamp(cfg.ReviewTimeoutHours, 0, 24 * 90);
            cfg.ClaimTimeoutHours         = KmhSafe.Clamp(cfg.ClaimTimeoutHours, 0, 24 * 90);
            return cfg;
        }

        public static void EnsureGenerated() => JsonFileStore.SaveIfMissing(KmhDataPaths.QuestsConfigFile, () => new QuestsConfig());
    }
}
