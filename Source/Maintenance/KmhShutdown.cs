using System;
using System.Runtime.InteropServices;
using System.Threading;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.Maintenance
{
    // Order matters: flushing stores while the scheduler still settles auctions writes half-settled state.
    internal static class KmhShutdown
    {
        // Each of the three waits before the flush; the launcher's wait for this process is built on it.
        internal const int StepWaitSeconds = 10;

        private static readonly object _lock = new object();
        private static bool _begun;
        private static readonly ManualResetEventSlim _done = new ManualResetEventSlim();

        // .NET 10 on Linux exits on these without raising ProcessExit.
        internal static readonly PosixSignal[] StopSignals = { PosixSignal.SIGTERM, PosixSignal.SIGINT };
        private static PosixSignalRegistration[] _signalHooks;   // held: a collected registration unhooks itself

        public static bool InProgress => _begun;
        internal static int SignalHooksHeld => _signalHooks?.Length ?? 0;

        public static void Begin()
        {
            bool first;
            lock (_lock)
            {
                first = !_begun;
                _begun = true;
            }
            // A second stop (two signals, or the exit after one) must not end the process under the first one's flush.
            if (!first) { _done.Wait(TimeSpan.FromSeconds(60)); return; }
            try { Flush(); }
            finally { _done.Set(); }
        }

        public static void HookStopSignals(Action stop) => HookStopSignals(stop, OperatingSystem.IsWindows());

        internal static void HookStopSignals(Action stop, bool windows)
        {
            if (windows) return;   // a Windows stop arrives as the launcher exiting, which already ends in ProcessExit
            lock (_lock)
                _signalHooks ??= Array.ConvertAll(StopSignals,
                    s => PosixSignalRegistration.Create(s, ctx => OnStopSignal(ctx, stop, Environment.Exit)));
        }

        internal static void OnStopSignal(PosixSignalContext ctx, Action stop, Action<int> exit)
        {
            ctx.Cancel = true;
            try { stop(); } catch { }
            exit(0);
        }

        internal static int FlushesForTest;

        private static void Flush()
        {
            Interlocked.Increment(ref FlushesForTest);
            // Admin and recovery stay privileged so the steps below are not gated against themselves.
            KmhMaintenanceGate.Enter(KmhMaintenanceReason.Shutdown);

            // After the gate, so no value move lands in a colony after its last save.
            try { KmhPlayerSaves.SaveAllBeforeStop(TimeSpan.FromSeconds(KmhPlayerSaves.StopWaitSeconds)); }
            catch (Exception ex) { ServerLog.Warn($"Shutdown: asking players to save failed: {ex.Message}"); }

            if (!KmhScheduler.StopAndDrain(TimeSpan.FromSeconds(StepWaitSeconds)))
                ServerLog.Warn($"Shutdown: a scheduler job was still running after {StepWaitSeconds}s - flushing anyway.");

            // Approved deposits held through maintenance, whose goods already left a colony.
            Features.Treasury.TreasuryHandler.LandHeld();

            // The gate stops new moves; one admitted before it may be between its writes and must finish first.
            if (!KmhValueOps.WaitForIdle(TimeSpan.FromSeconds(StepWaitSeconds)))
                ServerLog.Warn($"Shutdown: {KmhValueOps.InFlight} value move(s) still running after {StepWaitSeconds}s - flushing anyway.");

            // Before the config flush below, or a heartbeat in flight can persist a sequence after it.
            try
            {
                if (!Features.Global.KmhGlobalService.StopAndWait(TimeSpan.FromSeconds(StepWaitSeconds)))
                    ServerLog.Warn($"Shutdown: a Global heartbeat was still in flight after {StepWaitSeconds}s - flushing anyway.");
            }
            catch (Exception ex) { ServerLog.Warn($"Shutdown: Global heartbeat stop failed: {ex.Message}"); }

            // Parked with it: the world chat poller talks to the same directory on its own timer.
            try { Features.Discord.KmhWorldChatDiscordBridge.Stop(); }
            catch (Exception ex) { ServerLog.Warn($"Shutdown: world chat bridge stop failed: {ex.Message}"); }

            // The ledger holds entries no store snapshot contains.
            try { Persistence.TransactionLedger.Flush(); }
            catch (Exception ex) { ServerLog.Warn($"Shutdown: ledger flush failed: {ex.Message}"); }

            try { ServerLog.Info($"Shutdown flush: {KmhDataFlush.FlushAll()} store(s) saved."); }
            catch (Exception ex) { ServerLog.Warn($"Shutdown: store flush failed: {ex.Message}"); }

            // Extensions after the flush, since they may still want to read state.
            try { Extensibility.ExtensionLoader.ShutdownAll(); }
            catch (Exception ex) { ServerLog.Warn($"Shutdown: extension shutdown failed: {ex.Message}"); }

            // Its own loop would otherwise keep appending behind everything above.
            try { Persistence.TransactionLedger.Stop(); }
            catch (Exception ex) { ServerLog.Warn($"Shutdown: ledger stop failed: {ex.Message}"); }

            // Last, and bounded: everything above is worth recording, but a stuck sink must not hold the exit.
            try
            {
                ServerLog.Info($"Shutdown complete - {Persistence.JsonFileStore.DescribeHealth()}");
                Diagnostics.KmhLogSink.Stop(TimeSpan.FromSeconds(5));
            }
            catch { /* exiting anyway */ }
        }

        internal static void ResetForTest()
        {
            lock (_lock)
            {
                if (!_begun) return;
                _begun = false;
                _done.Reset();
            }
            KmhMaintenanceGate.Release();
            KmhScheduler.UnparkForTest();
        }

        internal static void UnhookStopSignalsForTest()
        {
            lock (_lock)
            {
                if (_signalHooks == null) return;
                foreach (PosixSignalRegistration h in _signalHooks) h.Dispose();
                _signalHooks = null;
            }
        }
    }
}
