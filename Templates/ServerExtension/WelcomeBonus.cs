using System;
using System.Collections.Generic;
using KMH.Sdk.Server;
using KMH.Sdk.Server.Apis;
using KMH.Sdk.Server.Events;

namespace WelcomeBonus
{
    // Template: a one-shot silver bonus on first join. The loader requires a parameterless constructor.
    public sealed class WelcomeBonusExtension : IKmhServerExtension
    {
        private const int    BonusAmount    = 100;
        private const string WelcomeMessage = "Welcome to the server! 100 silver has been added to your treasury.";

        public string Name    => "Welcome Bonus";
        public string Version => "1.0.0";

        private IKmhServerHost _host;
        private IExtensionStorage _storage;

        // Persisted, or every player claims the bonus again after a restart.
        private sealed class State
        {
            public List<string> Welcomed { get; set; } = new List<string>();
        }
        private State _state = new State();

        public void Register(IKmhServerHost host)
        {
            _host    = host;
            _storage = host.StorageFor(Name);

            if (_storage.TryLoad("welcomed_users.json", out State loaded) && loaded != null)
            {
                _state = loaded;
            }

            host.Events.PlayerJoined += OnPlayerJoined;

            host.Log.Info($"Registered. Bonus amount: {BonusAmount} silver. {_state.Welcomed.Count} users already welcomed.");
        }

        public void Shutdown()
        {
            // The event bus outlives the extension, so an un-removed handler can be called half-disposed.
            if (_host != null)
            {
                _host.Events.PlayerJoined -= OnPlayerJoined;
            }
            _host = null;
        }

        // Joins are raised on several threads: one lock, or two joins could both pay the bonus.
        private readonly object _gate = new object();

        private void OnPlayerJoined(PlayerJoinedEvent e)
        {
            IKmhServerHost host = _host;
            if (host == null || string.IsNullOrEmpty(e?.Username)) return;

            lock (_gate)
            {
                foreach (string u in _state.Welcomed)
                {
                    if (string.Equals(u, e.Username, StringComparison.OrdinalIgnoreCase))
                    {
                        host.Log.Verbose($"{e.Username} already welcomed previously - skipping bonus.");
                        return;
                    }
                }

                // Checked, or a refused deposit still marks the player welcomed and the bonus is never paid.
                if (!host.Treasury.DepositSilver(e.Username, BonusAmount, note: $"{Name} extension"))
                {
                    host.Log.Warn($"Treasury rejected the bonus deposit for {e.Username}.");
                    return;
                }

                _state.Welcomed.Add(e.Username);
                _storage.Save("welcomed_users.json", _state);
            }

            host.Log.Info($"Welcomed {e.Username} with {BonusAmount} silver. ({WelcomeMessage})");
        }
    }
}
