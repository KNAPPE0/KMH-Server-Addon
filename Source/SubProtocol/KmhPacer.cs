using System;
using System.Threading.Tasks;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.SubProtocol
{
    // The first request runs at once, then at most one per gap with the last one trailing, so a burst costs two runs.
    internal sealed class KmhPacer
    {
        private readonly int _gapMs;
        private readonly Action _run;
        private readonly string _what;
        private readonly object _gate = new object();
        private long _lastTicks;
        private bool _trailing;

        internal KmhPacer(int gapMs, Action run, string what) { _gapMs = gapMs; _run = run; _what = what; }

        internal void Request()
        {
            long now = DateTime.UtcNow.Ticks;
            long wait;
            lock (_gate)
            {
                if (_trailing) return;
                wait = _lastTicks + TimeSpan.FromMilliseconds(_gapMs).Ticks - now;
                if (wait > 0) _trailing = true;
                else _lastTicks = now;
            }
            if (wait <= 0) { _run(); return; }
            _ = Task.Delay(TimeSpan.FromTicks(wait)).ContinueWith(_ =>
            {
                lock (_gate) { _trailing = false; _lastTicks = DateTime.UtcNow.Ticks; }
                try { _run(); }
                catch (Exception ex) { ServerLog.Warn($"{_what}: a paced snapshot broadcast failed: {ex.Message}"); }
            });
        }
    }
}
