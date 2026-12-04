using System;
using System.Collections.Generic;
using KMHServerAddon.Features.LinkedAccounts;

namespace KMHServerAddon.Features.Discord
{
    internal static class DiscordPlayerAnnouncer
    {
        private const int PruneIntervalMs = 60_000;

        private static readonly object _lock = new object();
        private static readonly HashSet<string> _joined
            = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static long _lastPruneUtcTicks;

        // A player can sit in Config Enforcement's consent for minutes, so the wait follows the connection, slower after the first three.
        internal const int AdmissionPollMs = 2_000, AdmissionWaitMs = 180_000, SlowPollMs = 10_000, MaxWaitMs = 2 * 3600 * 1000;

        internal static bool Admitted(ServerClient client, string username)
            => !Moderation.BanGate.IsBannedAccount(username) && !Enforcement.EnforcementAdmission.IsHeld(client)
               && client != null && Network.ServerClients.ContainsKey(client);

        public static void AnnounceWhenAdmitted(ServerClient client)
        {
            string username = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrWhiteSpace(username)) return;
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    for (int waited = 0; waited < MaxWaitMs; )
                    {
                        int step = waited < AdmissionWaitMs ? AdmissionPollMs : SlowPollMs;
                        await System.Threading.Tasks.Task.Delay(step).ConfigureAwait(false);
                        waited += step;
                        if (Admitted(client, username)) { AnnounceJoined(username); return; }
                        if (Enforcement.EnforcementAdmission.WasRefused(client) || !Network.ServerClients.ContainsKey(client)) return;
                    }
                }
                catch (Exception ex) { Diagnostics.ServerLog.Verbose($"Discord: join announcement for {username} skipped: {ex.Message}"); }
            });
        }

        public static void AnnounceJoined(string username)
        {
            if (string.IsNullOrWhiteSpace(username)) return;

            bool fresh;
            List<string> gone;
            lock (_lock)
            {
                gone = PruneStaleLocked();
                fresh = _joined.Add(username);
            }
            // A client that vanished without a disconnect still leaves, once, like any other.
            if (gone != null) foreach (string u in gone) Departed(u);
            if (!fresh) return;

            string display = ResolveDisplay(username);
            string text    = $"🟢 **{display}** has joined the server!";
            PostIfConfigured(text);

            // Raised under the same dedup as the Discord post, so an extension sees one join per session.
            Extensibility.KmhEventBus.Instance.RaisePlayerJoined(
                new KMH.Sdk.Server.Events.PlayerJoinedEvent { Username = username });
        }

        public static void AnnounceLeft(string username)
        {
            if (string.IsNullOrWhiteSpace(username)) return;

            bool wasTracked;
            lock (_lock) { wasTracked = _joined.Remove(username); }
            // Only after a matching join, so a duplicate disconnect cannot produce a second leave line.
            if (wasTracked) Departed(username);
        }

        private static void Departed(string username)
        {
            PostIfConfigured($"⚫ **{ResolveDisplay(username)}** has left the server!");
            Extensibility.KmhEventBus.Instance.RaisePlayerLeft(
                new KMH.Sdk.Server.Events.PlayerLeftEvent { Username = username });
        }

        public static void Clear()
        {
            lock (_lock)
            {
                _joined.Clear();
                _lastPruneUtcTicks = 0;
            }
        }

        private static string ResolveDisplay(string username)
        {
            if (LinkedAccountsStore.TryGetLink(username, out string discord)
                && !string.IsNullOrEmpty(discord))
            {
                return $"{DiscordText.SafeName(username)} ({DiscordText.SafeName(discord)})";
            }
            return DiscordText.SafeName(username);
        }

        private static void PostIfConfigured(string text)
        {
            DiscordConfig cfg = DiscordBridge.Config;
            if (cfg == null) return;
            DiscordBridge.PostToChannel(cfg.PlayerAnnounceChannelId, text);
        }

        // Caller must hold _lock; this catches a client that vanished without OnDisconnect ever firing. Returns who left.
        private static List<string> PruneStaleLocked()
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long ivlTicks = TimeSpan.FromMilliseconds(PruneIntervalMs).Ticks;
            if (_lastPruneUtcTicks != 0 && nowTicks - _lastPruneUtcTicks < ivlTicks) return null;
            _lastPruneUtcTicks = nowTicks;

            HashSet<string> connected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (TCPNetwork.ServerClient sc in Network.ServerClients.Keys)
                {
                    string u = sc?.GetData<UserFile>()?.Username;
                    if (!string.IsNullOrEmpty(u)) connected.Add(u);
                }
            }
            catch { return null; }

            List<string> stale = null;
            foreach (string u in _joined)
                if (!connected.Contains(u)) (stale ??= new List<string>()).Add(u);
            if (stale != null) foreach (string u in stale) _joined.Remove(u);
            return stale;
        }
    }
}
