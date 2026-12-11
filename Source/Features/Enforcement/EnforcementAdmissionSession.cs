using System;

namespace KMHServerAddon.Features.Enforcement
{
    // A ticket belongs to one authenticated connection. The caller serializes policy changes with this session.
    internal sealed class EnforcementAdmissionSession
    {
        internal enum Phase { AwaitingHello, AwaitingVerification, Released, Failed }
        internal readonly object Sync = new object();
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly string ServerId;
        internal readonly string ProfileHash;
        internal readonly long Generation;
        internal readonly string Policy;
        internal readonly bool EnforcementRequired;
        internal Phase State { get; private set; } = Phase.AwaitingHello;
        private bool _enforcementDone, _identityDone;

        internal EnforcementAdmissionSession(string serverId, string profileHash, long generation, string policy = "",
                                             bool enforcementRequired = true, bool identityProven = false)
        {
            ServerId = serverId;
            ProfileHash = profileHash ?? "";
            Generation = generation;
            Policy = policy;
            EnforcementRequired = enforcementRequired;
            _identityDone = identityProven;
        }

        internal bool AcceptHello(bool capable)
        {
            lock (Sync)
            {
                if (State == Phase.Failed || State == Phase.Released) return false;
                if (!capable) { State = Phase.Failed; return false; }
                State = Phase.AwaitingVerification;
                return true;
            }
        }

        internal bool TryRelease(string id, string serverId, string hash, long generation, bool active)
        {
            lock (Sync)
            {
                if (!EnforcementRequired || State != Phase.AwaitingVerification || !active || id != Id || serverId != ServerId
                    || hash != ProfileHash || generation != Generation) return false;
                _enforcementDone = true;
                return ReleaseIfReadyLocked();
            }
        }

        // Either condition may arrive first; whichever completes the pair releases, once.
        internal bool ProveIdentity()
        {
            lock (Sync)
            {
                if (State == Phase.Failed || State == Phase.Released) return false;
                _identityDone = true;
                return ReleaseIfReadyLocked();
            }
        }

        internal bool TryReleaseIfReady() { lock (Sync) return ReleaseIfReadyLocked(); }

        private bool ReleaseIfReadyLocked()
        {
            if (State != Phase.AwaitingVerification || !_identityDone || (EnforcementRequired && !_enforcementDone)) return false;
            State = Phase.Released;
            return true;
        }

        internal void Fail() { lock (Sync) State = Phase.Failed; }

        // Only a session still waiting can time out; one already refused or released has nothing left to expire.
        internal bool Pending { get { lock (Sync) return State == Phase.AwaitingHello || State == Phase.AwaitingVerification; } }

        internal bool IdentityPending { get { lock (Sync) return !_identityDone && (State == Phase.AwaitingHello || State == Phase.AwaitingVerification); } }
    }
}
