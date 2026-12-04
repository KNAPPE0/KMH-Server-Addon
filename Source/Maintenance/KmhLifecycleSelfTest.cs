using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using KMHServerAddon.Features.Enforcement;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Maintenance
{
    // Where the server could report a change as landed while the disk did not.
    internal static class KmhLifecycleSelfTest
    {
        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe) => Diagnostics.KmhSelfTestResult.Check(r, name, probe);

            Check("Ledger: an append that fails leaves the entry pending, and the retry writes it once", () =>
            {
                TransactionLedger.Flush();
                if (TransactionLedger.PendingCountForTest != 0) return (false, "ledger was not idle");

                string note = "selftest-append-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                TransactionLedger.Record("_selftest", "selftest", "deposit", 42, "", note);

                int held;
                using (TransactionLedger.FailAppendForTest(() => "injected: disk full"))
                {
                    TransactionLedger.Flush();
                    held = TransactionLedger.PendingCountForTest;
                }
                // Dequeuing straight into the write loses the entry from memory and file at once when the write fails.
                bool kept = held == 1;

                TransactionLedger.Flush();
                bool drained = TransactionLedger.PendingCountForTest == 0;

                int written = 0;
                foreach (string line in TransactionLedger.ReadRecent(200))
                    if (line != null && line.Contains(note)) written++;
                bool exactlyOnce = written == 1;

                bool ok = kept && drained && exactlyOnce;
                return (ok, ok ? "held while the disk refused, then written exactly once"
                              : $"heldPending={held} (expected 1), drained={drained}, durableCopies={written} (expected 1)");
            });

            Check("Enforcement: a profile the disk refused is not the active one", () =>
            {
                string before = EnforcementProfile.Hash;
                byte[] candidate = MinimalZip();

                bool published;
                try
                {
                    EnforcementProfile.FailWriteForTest = () => "injected: disk full";
                    published = EnforcementProfile.SetProfile(candidate, null, DateTime.UtcNow.Ticks);
                }
                finally { EnforcementProfile.FailWriteForTest = null; }

                // Reported as published while the disk keeps the old one means clients pull rules that vanish.
                bool unchanged = EnforcementProfile.Hash == before;
                bool ok = !published && unchanged;
                return (ok, ok ? "refused, previous profile still active"
                              : $"published={published}, hashChanged={!unchanged}");
            });

            Check("Shutdown: mutations stop and the scheduler drains before the final flush", () =>
            {
                bool openBefore = KmhAdmission.AllowsValueMutation(KmhIngress.ClientApi, out _);
                int flushes0 = KmhShutdown.FlushesForTest;
                KmhShutdown.Begin();

                bool barred    = !KmhAdmission.AllowsValueMutation(KmhIngress.ClientApi, out _);
                // Recovery stays privileged, or the very steps that reach a durable state are gated against it.
                bool recoveryOk = KmhAdmission.AllowsValueMutation(KmhIngress.Recovery, out _);
                bool drained   = !KmhScheduler.IsBusy;
                KmhShutdown.Begin();   // ProcessExit can fire alongside an explicit stop
                bool idempotent = KmhShutdown.FlushesForTest == flushes0 + 1;

                KmhShutdown.ResetForTest();
                bool reopened = KmhAdmission.AllowsValueMutation(KmhIngress.ClientApi, out _);
                bool ok = openBefore && barred && recoveryOk && drained && idempotent && reopened;
                return (ok, ok ? "ordinary mutation barred, recovery still allowed, scheduler idle, one flush for two stops"
                              : $"openBefore={openBefore}, barred={barred}, recoveryOk={recoveryOk}, " +
                                $"schedulerIdle={drained}, flushes={KmhShutdown.FlushesForTest - flushes0}, reopened={reopened}");
            });

            Check("Shutdown: SIGTERM and SIGINT are hooked and held, in the server and in its launcher", () =>
            {
                bool listed = Array.IndexOf(KmhShutdown.StopSignals, PosixSignal.SIGTERM) >= 0
                           && Array.IndexOf(KmhShutdown.StopSignals, PosixSignal.SIGINT) >= 0;
                bool server = KmhIlReader.CallsMadeBy("KMHServerAddon.Main_", "RegisterShutdownFlush").Contains("HookStopSignals");
                bool launcher = KmhIlReader.CallsMadeBy("KMHServerAddon.Bootstrap", "ReExecWithR2RDisabled").Contains("HookStopSignals");
                // A live Linux server already holds them; anywhere else they are hooked for the check and unhooked after.
                bool mine = KmhShutdown.SignalHooksHeld == 0;
                int onThisHost = KmhShutdown.SignalHooksHeld;
                if (mine)
                {
                    KmhShutdown.HookStopSignals(() => { });
                    onThisHost = KmhShutdown.SignalHooksHeld;
                    KmhShutdown.HookStopSignals(() => { }, windows: false);
                }
                int held = KmhShutdown.SignalHooksHeld;
                if (mine) KmhShutdown.UnhookStopSignalsForTest();
                bool platform = onThisHost == (OperatingSystem.IsWindows() ? 0 : KmhShutdown.StopSignals.Length);
                bool ok = listed && server && launcher && platform && held == KmhShutdown.StopSignals.Length;
                return (ok, $"listed={listed}, server={server}, launcher={launcher}, onThisHost={onThisHost} "
                          + $"(windows={OperatingSystem.IsWindows()}), held={held}/{KmhShutdown.StopSignals.Length}");
            });

            Check("Shutdown: a stop signal saves before it exits; a second signal waits for that save, and nothing flushes twice", () =>
            {
                bool openBefore = KmhAdmission.AllowsValueMutation(KmhIngress.ClientApi, out _);
                int flushes0 = KmhShutdown.FlushesForTest;
                var holding = new ManualResetEventSlim();
                var release = new ManualResetEventSlim();
                // A move in flight holds the first flush at WaitForIdle, where a second signal could exit under it.
                new Thread(() => { KmhValueOps.Enter(); holding.Set(); release.Wait(10000); KmhValueOps.Leave(); }) { IsBackground = true }.Start();
                var ctx = new[] { new PosixSignalContext(PosixSignal.SIGINT), new PosixSignalContext(PosixSignal.SIGTERM) };
                var exited = new[] { new ManualResetEventSlim(), new ManualResetEventSlim() };
                var codes = new[] { -1, -1 };
                void Signal(int i) => new Thread(() => KmhShutdown.OnStopSignal(ctx[i], KmhShutdown.Begin, c => { codes[i] = c; exited[i].Set(); }))
                                      { IsBackground = true }.Start();
                bool early;
                try
                {
                    holding.Wait(2000);
                    Signal(0);
                    var sw = Stopwatch.StartNew();
                    while (!KmhShutdown.InProgress && sw.ElapsedMilliseconds < 2000) Thread.Sleep(5);
                    Signal(1);
                    early = exited[0].Wait(400) || exited[1].IsSet;
                }
                finally { release.Set(); }
                // As long as a second signal waits: durable writes on a slow disk outlast 20 s.
                bool both = exited[0].Wait(60000) && exited[1].Wait(60000);

                KmhShutdown.Begin();   // the ProcessExit that the handler's Environment.Exit raises
                KmhShutdown.ResetForTest();
                bool reopened = KmhAdmission.AllowsValueMutation(KmhIngress.ClientApi, out _);
                bool cancelled = ctx[0].Cancel && ctx[1].Cancel;
                bool flushedOnce = KmhShutdown.FlushesForTest == flushes0 + 1;
                bool ok = openBefore && !early && both && codes[0] == 0 && codes[1] == 0 && cancelled && flushedOnce && reopened;
                return (ok, ok ? "both signals cancelled, neither exited until the one flush finished"
                              : $"openBefore={openBefore}, exitedDuringFlush={early}, bothExited={both}, codes={codes[0]}/{codes[1]}, "
                                + $"cancelled={cancelled}, flushes={KmhShutdown.FlushesForTest - flushes0}, reopened={reopened}");
            });

            Check("Video queue: a backlog is bounded rather than growing until the process dies", () =>
            {
                // Capping concurrency is not enough: a queued job is never swept, so the backlog needs its own cap.
                bool bounded = Features.Media.KmhVideoHandler.MaxWaitingJobs > 0
                            && Features.Media.KmhVideoHandler.MaxWaitingJobs <= 256;
                bool idle = Features.Media.KmhVideoHandler.WaitingCountForTest <= Features.Media.KmhVideoHandler.MaxWaitingJobs;
                bool ok = bounded && idle;
                return (ok, ok ? $"waiting queue capped at {Features.Media.KmhVideoHandler.MaxWaitingJobs}"
                              : $"bounded={bounded}, withinCap={idle}");
            });

            return r;
        }

        private static byte[] MinimalZip()
        {
            using var ms = new System.IO.MemoryStream();
            using (var za = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
            using (var w = new System.IO.StreamWriter(za.CreateEntry("selftest.txt").Open()))
                w.Write("selftest");
            return ms.ToArray();
        }
    }
}
