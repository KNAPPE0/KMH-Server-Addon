using System;

namespace KMHServerAddon.Features.Frontier
{
    // Reclaim cost and reward move with the population: a busier server is a bigger contest, not a cheaper one.
    internal static class FrontierScale
    {
        // Pure, so the curve can be proven without a server: the caller supplies both counts.
        internal static double For(int online, int known, FrontierConfig cfg)
        {
            if (cfg == null) return 1d;
            double scale = 1d
                         + Math.Max(0, online - 1) * cfg.ReclaimScalePerActivePlayer
                         + Math.Max(0, known  - 1) * cfg.ReclaimScalePerKnownPlayer;
            double ceiling = Math.Max(1d, cfg.ReclaimScaleMax);
            return scale < 1d ? 1d : (scale > ceiling ? ceiling : scale);
        }

        // Counted here and nowhere else, so cost and reward can never be sized from different populations.
        internal static double Live(FrontierConfig cfg) => For(OnlineCount(), KnownCount(), cfg);

        internal static int Cost(FrontierConfig cfg, double scale)
            => Grow(cfg?.ReclaimMaterialQty ?? 0, scale, 1, 100000);

        internal static int Reward(FrontierConfig cfg, double scale)
            => Grow(cfg?.ReclaimRewardSilver ?? 0, scale, 0, 10000000);

        // NaN takes the floor rather than casting to an undefined int.
        private static int Grow(int baseValue, double scale, int lo, int hi)
            => (int)Util.KmhSafe.Clamp(Math.Round(baseValue * (scale <= 0d ? 1d : scale), MidpointRounding.AwayFromZero), lo, hi);

        private static int OnlineCount()
        {
            int n = 0;
            try
            {
                foreach (TCPNetwork.ServerClient c in TCPNetwork.Network.ServerClients.Keys)
                    if (c?.IsVerified == true && Simulation.SimulatedAccounts.IsPerson(c.GetData<UserFile>()?.Username)) n++;
            }
            catch { }
            return n;
        }

        // People only: simulated playtest accounts have no colony to send to an outpost.
        private static int KnownCount()
        {
            try
            {
                int n = 0;
                foreach (string u in PlayerStats.PlayerStatsStore.UsernamesByLastSeen()) if (Simulation.SimulatedAccounts.IsPerson(u)) n++;
                return n;
            }
            catch { return 0; }
        }
    }
}
