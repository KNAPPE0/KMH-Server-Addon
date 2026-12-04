using System;
using System.Collections.Concurrent;
using System.Threading;

namespace KMHServerAddon.Security
{
    internal sealed class KmhSeenGuard
    {
        private readonly ConcurrentDictionary<string, long> _seen = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        private readonly long _windowTicks;
        private int  _prunes;
        private long _lastPruneTicks = long.MinValue;

        public KmhSeenGuard(TimeSpan window) { _windowTicks = window.Ticks; }

        public int Count => _seen.Count;
        internal int Prunes => Volatile.Read(ref _prunes);

        // TryAdd/TryUpdate, not read-then-write: two copies arriving together would both read "not seen" and both proceed.
        public bool MarkIfNew(string key, long nowTicks)
        {
            if (string.IsNullOrEmpty(key)) return true;   // no key to dedup on: never suppress
            while (true)
            {
                if (_seen.TryAdd(key, nowTicks))
                {
                    // At most one scan per eighth of a window: a burst of live ids is never rescanned on every add.
                    if (nowTicks - _windowTicks / 8 >= Volatile.Read(ref _lastPruneTicks)) Prune(nowTicks);
                    return true;
                }
                if (!_seen.TryGetValue(key, out long seenAt)) continue;    // pruned underneath: try to claim again
                if (nowTicks - seenAt < _windowTicks) return false;        // duplicate within the window
                if (_seen.TryUpdate(key, nowTicks, seenAt)) return true;   // expired, and this call took it over
            }
        }

        public bool MarkIfNew(string key) => MarkIfNew(key, DateTime.UtcNow.Ticks);

        // For a caller that marks before it acts: nothing happened, so the key must work again, not stay claimed.
        public void Release(string key)
        {
            if (!string.IsNullOrEmpty(key)) _seen.TryRemove(key, out _);
        }

        // Never a wholesale clear at a size limit: a replayed id would read as new and could re-run a withdrawal.
        private void Prune(long nowTicks)
        {
            Volatile.Write(ref _lastPruneTicks, nowTicks);
            Interlocked.Increment(ref _prunes);
            foreach (var kv in _seen)
                if (nowTicks - kv.Value >= _windowTicks)
                    _seen.TryRemove(kv.Key, out _);
        }
    }
}
