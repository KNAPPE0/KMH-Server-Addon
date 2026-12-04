using System;
using System.Collections.Generic;
using System.Reflection;

namespace KMHServerAddon.Diagnostics
{
    // A skip is not a pass: ok stays FALSE, so a harness unaware of the marker fails rather than counting it.
    internal static class KmhSelfTestResult
    {
        public const string SkipPrefix = "SKIP: ";

        public static (string, bool, string) Skipped(string name, string why)
            => (name, false, SkipPrefix + (string.IsNullOrEmpty(why) ? "prerequisite unavailable" : why));

        public static bool IsSkip(string detail)
            => detail != null && detail.StartsWith(SkipPrefix, StringComparison.Ordinal);

        // Puts captured state back when a suite ends, so what a check changed never leaks into the next suite.
        internal static IDisposable OnDispose(Action restore) => new Restorer(restore);
        private sealed class Restorer : IDisposable
        {
            private Action _restore;
            public Restorer(Action restore) => _restore = restore;
            public void Dispose() { _restore?.Invoke(); _restore = null; }
        }

        // A crash test that never crashed proves nothing, so a cut records whether its phase was reached.
        internal sealed class CrashPoint
        {
            private readonly string _phase;
            internal bool Fired { get; private set; }
            internal CrashPoint(string phase) => _phase = phase;
            internal void At(string phase)
            {
                if (phase != _phase) return;
                Fired = true;
                throw new OperationCanceledException("selftest: process died at " + phase);
            }
        }

        // One check, isolated: a throw fails this row with the real error instead of ending the suite.
        public static void Check(this List<(string, bool, string)> r, string name, Func<(bool ok, string detail)> probe)
        {
            try { (bool ok, string detail) = probe(); r.Add((name, ok, detail)); }
            catch (Exception ex)
            {
                Exception e = ex is TargetInvocationException t && t.InnerException != null ? t.InnerException : ex;
                r.Add((name, false, $"threw: {e.GetType().Name}: {e.Message}"));
            }
        }
    }
}
