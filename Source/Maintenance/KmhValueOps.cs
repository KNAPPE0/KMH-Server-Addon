using System;
using System.Threading;

namespace KMHServerAddon.Maintenance
{
    // A reset, backup or shutdown closes the gate then waits for these, so no move from any ingress lands inside it.
    internal static class KmhValueOps
    {
        private static int _inFlight, _copying;
        [ThreadStatic] private static int _mine;

        public static int InFlight => Volatile.Read(ref _inFlight);

        // Bounded so a stalled copy refuses admin moves instead of hanging the thread that asked.
        internal static TimeSpan CopyWait = TimeSpan.FromSeconds(60);

        // Counted before admission is read, so a barrier that just closed the gate waits for this move or refuses it.
        // The gate admits admin and recovery anyway, so a new one waits out a backup's copy rather than land half in it.
        public static Scope Begin(KmhIngress from, out string refusal)
        {
            while (true)
            {
                Enter();
                if (!KmhAdmission.AllowsValueMutation(from, out refusal)) { Leave(); return null; }
                if (_mine > 1 || Volatile.Read(ref _copying) == 0) return new Scope();
                Leave();
                TimeSpan wait = CopyWait;
                if (!SpinWait.SpinUntil(() => Volatile.Read(ref _copying) == 0, wait))
                {
                    refusal = $"A backup has been copying Colony Nexus data for over {wait.TotalSeconds:0} s, so nothing was changed - try again once it finishes.";
                    return null;
                }
            }
        }

        // From before a backup waits for idle until its copy is done.
        internal static void BeginCopy() => Interlocked.Increment(ref _copying);
        internal static void EndCopy() => Interlocked.Decrement(ref _copying);

        public static Scope BeginFeature(KmhIngress from, string feature, out string refusal)
        {
            Enter();
            if (KmhAdmission.AllowsPlayerFeature(from, feature, out refusal)) return new Scope();
            Leave();
            return null;
        }

        internal static void Enter() { Interlocked.Increment(ref _inFlight); _mine++; }
        internal static void Leave() { _mine--; Interlocked.Decrement(ref _inFlight); }

        // Bounded so a stuck move cannot hold a barrier; the caller's own moves are skipped or it would wait on itself.
        public static bool WaitForIdle(TimeSpan max)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref _inFlight) - _mine > 0)
            {
                if (sw.Elapsed >= max) return false;
                Thread.Sleep(10);
            }
            return true;
        }

        // Null when admitted moves outlast max: the gate reopens and the caller must not go on over a live write.
        public static Barrier Quiesce(KmhMaintenanceReason reason, TimeSpan max, out string refusal)
        {
            refusal = null;
            KmhMaintenanceGate.Enter(reason);
            if (WaitForIdle(max)) return new Barrier();
            KmhMaintenanceGate.Release();
            refusal = $"{InFlight - _mine} value move(s) were still running after {max.TotalSeconds:0}s";
            return null;
        }

        // Disposed on the thread that began it: every scope wraps a synchronous move, never an await.
        internal sealed class Scope : IDisposable
        {
            private int _done;
            public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) Leave(); }
        }

        internal sealed class Barrier : IDisposable
        {
            private int _done;
            public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) KmhMaintenanceGate.Release(); }
        }
    }
}
