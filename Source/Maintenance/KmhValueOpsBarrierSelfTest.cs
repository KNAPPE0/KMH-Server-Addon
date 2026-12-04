using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using KMHServerAddon.Features.Treasury;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Maintenance
{
    // Each case holds a move open on its own thread on purpose: barriers must wait for every ingress, never hang.
    internal static class KmhValueOpsBarrierSelfTest
    {
        public static List<(string Name, bool Ok, string Detail)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe) => Diagnostics.KmhSelfTestResult.Check(r, name, probe);

            (Thread worker, ManualResetEventSlim release) Hold(KmhIngress from)
            {
                var started = new ManualResetEventSlim(false);
                var release = new ManualResetEventSlim(false);
                var t = new Thread(() =>
                {
                    using (KmhValueOps.Scope op = KmhValueOps.Begin(from, out _)) { started.Set(); release.Wait(10000); }
                }) { IsBackground = true };
                t.Start();
                started.Wait(5000);
                return (t, release);
            }

            Check("Barrier: moves from Discord, the scheduler, chat and extensions are counted, and a closed gate refuses the next", () =>
            {
                var held = new List<(Thread, ManualResetEventSlim)>();
                foreach (KmhIngress from in new[] { KmhIngress.Discord, KmhIngress.Scheduler, KmhIngress.Sdk, KmhIngress.ClientChat })
                    held.Add(Hold(from));
                int counted = KmhValueOps.InFlight;
                bool refused;
                KmhMaintenanceGate.Enter(KmhMaintenanceReason.Backup);
                try
                {
                    using (KmhValueOps.Scope late = KmhValueOps.Begin(KmhIngress.Discord, out string why))
                        refused = late == null && !string.IsNullOrEmpty(why);
                }
                finally { KmhMaintenanceGate.Release(); }
                foreach ((Thread t, ManualResetEventSlim rel) in held) { rel.Set(); t.Join(5000); }
                bool drained = KmhValueOps.WaitForIdle(TimeSpan.FromSeconds(2));
                bool ok = counted >= 4 && refused && drained;
                return (ok, $"counted={counted} (4 held), refusedWhileClosed={refused}, drainedAfter={drained}");
            });

            Check("Barrier: a backup waits for a move already running, then copies", () =>
            {
                (Thread t, ManualResetEventSlim release) = Hold(KmhIngress.Discord);
                string dir = null, err = null;
                bool made = false;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                long doneMs = -1;
                var backup = new Thread(() => { made = KmhDataBackup.TryCreate("selftest-barrier", out dir, out err); doneMs = clock.ElapsedMilliseconds; }) { IsBackground = true };
                try
                {
                    backup.Start();
                    // Closed before it waits, so nothing new starts writing into what it is about to copy; a busy disk
                    // can delay the closing itself, so it is awaited rather than sampled.
                    bool closed = SpinWait.SpinUntil(() => KmhMaintenanceGate.IsActive, 10000);
                    bool waited = !backup.Join(400);
                    release.Set(); t.Join(5000);
                    long releasedMs = clock.ElapsedMilliseconds;
                    bool finished = backup.Join(60000);
                    bool ok = waited && closed && finished && made && dir != null && Directory.Exists(dir);
                    return (ok, ok ? "waited for the purchase, then copied"
                                   : $"waited={waited}, gateClosed={closed}, finished={finished}, made={made} ({err}); released at {releasedMs} ms, "
                                     + $"backup done at {doneMs} ms, value moves still in flight {KmhValueOps.InFlight}, data files {SafeCount(KmhDataPaths.Folder)}");
                }
                finally
                {
                    release.Set(); t.Join(5000); backup.Join(60000);
                    if (dir != null) try { Directory.Delete(dir, recursive: true); } catch { }
                }
            });

            // The gate admits admin moves, so one started mid-backup would land half in the copy unless it waits.
            Check("Barrier: an admin move started while a backup runs waits for the copy, then goes ahead", () =>
            {
                (Thread t, ManualResetEventSlim release) = Hold(KmhIngress.Discord);
                string dir = null, err = null;
                bool made = false;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                long doneMs = -1;
                var admitted = new ManualResetEventSlim(false);
                var backup = new Thread(() => { made = KmhDataBackup.TryCreate("selftest-barrier", out dir, out err); doneMs = clock.ElapsedMilliseconds; }) { IsBackground = true };
                var admin = new Thread(() => { using (KmhValueOps.Begin(KmhIngress.Admin, out _)) admitted.Set(); }) { IsBackground = true };
                try
                {
                    backup.Start();
                    bool closed = SpinWait.SpinUntil(() => KmhMaintenanceGate.IsActive, 10000);
                    admin.Start();
                    bool heldOff = !admitted.Wait(300);
                    release.Set(); t.Join(5000);
                    long releasedMs = clock.ElapsedMilliseconds;
                    // A slow disk can stretch the copy well past a second; the check is about order, not speed.
                    bool finished = backup.Join(60000), ran = admitted.Wait(5000);
                    bool ok = closed && heldOff && finished && made && ran;
                    return (ok, $"gateClosed={closed}, adminHeldOff={heldOff}, backupFinished={finished}, made={made} ({err}), adminRanAfter={ran}; "
                              + $"released at {releasedMs} ms, backup done at {doneMs} ms");
                }
                finally
                {
                    release.Set(); t.Join(5000); backup.Join(60000); admin.Join(5000);
                    if (dir != null) try { Directory.Delete(dir, recursive: true); } catch { }
                }
            });

            // A stalled copy is held open by hand; the admin thread is joined with a bound, so an unbounded wait fails, not hangs.
            Check("Barrier: an admin move waits for a backup's copy only so long, then refuses instead of running uncounted", () =>
            {
                TimeSpan had = KmhValueOps.CopyWait;
                int baseline = KmhValueOps.InFlight;
                bool admitted = false, returned = false, commandRan = false, dispatched = false;
                string why = null;
                var said = new List<string>();
                var admin = new Thread(() =>
                {
                    using (KmhValueOps.Scope op = KmhValueOps.Begin(KmhIngress.Admin, out why)) admitted = op != null;
                }) { IsBackground = true };
                var command = new Thread(() =>
                    AdminCommands.KmhServerCommands.Dispatch(new[] { "cancel" }, true, "selftest", l => { lock (said) said.Add(l); })) { IsBackground = true };
                KmhValueOps.BeginCopy();
                try
                {
                    KmhValueOps.CopyWait = TimeSpan.FromMilliseconds(200);
                    admin.Start();
                    returned = admin.Join(3000);
                    command.Start();
                    dispatched = command.Join(3000);
                    lock (said) commandRan = said.Exists(l => !l.Contains("backup"));
                }
                finally { KmhValueOps.EndCopy(); KmhValueOps.CopyWait = had; admin.Join(5000); command.Join(5000); }
                bool refusedCommand;
                lock (said) refusedCommand = said.Count == 1 && said[0].Contains("backup");
                bool ok = returned && !admitted && (why ?? "").Contains("backup") && dispatched && refusedCommand && !commandRan
                       && KmhValueOps.InFlight == baseline;
                return (ok, $"returned={returned} admitted={admitted} refusal='{why}'; command returned={dispatched} ran={commandRan} said='{string.Join(" | ", said)}'; inFlight {KmhValueOps.InFlight} (was {baseline})");
            });

            Check("Barrier: a backup refuses rather than copy while a move outlasts its wait, and reopens the gate", () =>
            {
                TimeSpan had = KmhDataBackup.QuiesceWait;
                (Thread t, ManualResetEventSlim release) = Hold(KmhIngress.Sdk);
                bool made;
                string dir = null, err;
                try
                {
                    KmhDataBackup.QuiesceWait = TimeSpan.FromMilliseconds(200);
                    made = KmhDataBackup.TryCreate("selftest-barrier", out dir, out err);
                }
                finally
                {
                    KmhDataBackup.QuiesceWait = had;
                    release.Set(); t.Join(5000);
                    if (dir != null) try { Directory.Delete(dir, recursive: true); } catch { }
                }
                bool reopened = !KmhMaintenanceGate.IsActive;
                bool ok = !made && dir == null && err != null && err.Contains("still running") && reopened;
                return (ok, ok ? "refused, nothing copied, gate open again" : $"made={made}, error={err ?? "none"}, gateReopened={reopened}");
            });

            Check("Barrier: a marketplace reload refuses while a move runs, and reopens the gate", () =>
            {
                TimeSpan had = KmhDataBackup.QuiesceWait;
                (Thread t, ManualResetEventSlim release) = Hold(KmhIngress.Sdk);
                var said = new List<string>();
                try
                {
                    KmhDataBackup.QuiesceWait = TimeSpan.FromMilliseconds(200);
                    AdminCommands.KmhCleanupCommands.ReloadMarketplace(said.Add);
                }
                finally { KmhDataBackup.QuiesceWait = had; release.Set(); t.Join(5000); }
                bool refused = said.Exists(l => l.Contains("NOT reloaded"));
                bool reopened = !KmhMaintenanceGate.IsActive;
                return (refused && reopened, $"refused={refused} gateReopened={reopened} said='{string.Join(" | ", said)}'");
            });

            Check("Barrier: an economy reset purges nothing while a move runs, and finishes on its retry", () =>
            {
                string who = "selftest_barrier_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                TimeSpan had = Features.Economy.KmhEconomyReset.QuiesceWait;
                Features.Economy.KmhEconomyReset.ResetForTest();
                Features.Economy.EconomyResetStore.Forget(who);
                (Thread t, ManualResetEventSlim release) = (null, null);
                try
                {
                    if (!TreasuryStore.DepositSilver(who, 500, "selftest seed")) return (false, "seed");
                    (t, release) = Hold(KmhIngress.Scheduler);
                    Features.Economy.KmhEconomyReset.QuiesceWait = TimeSpan.FromMilliseconds(200);
                    if (!Features.Economy.KmhEconomyReset.Begin(who, "", Features.Economy.KmhResetScope.Player, out string why))
                        return (false, "begin: " + why);
                    Features.Economy.KmhEconomyReset.Run(who);
                    long during = TreasuryStore.GetPersonalSilver(who);
                    bool stalled = Features.Economy.KmhEconomyReset.StalledForTest && Features.Economy.KmhEconomyReset.InProgress;
                    release.Set(); t.Join(5000);
                    bool resumed = Features.Economy.KmhEconomyReset.ResumeStalled();
                    long after = TreasuryStore.GetPersonalSilver(who);
                    bool done = !Features.Economy.KmhEconomyReset.InProgress;
                    bool ok = during == 500 && stalled && resumed && after == 0 && done;
                    return (ok, ok ? "held off while the move ran, purged on the retry"
                                  : $"silverDuring={during}, stalled={stalled}, resumed={resumed}, silverAfter={after}, finished={done}"
                                    + (during != 500 ? " - PURGED UNDER A RUNNING MOVE" : ""));
                }
                finally
                {
                    release?.Set(); t?.Join(5000);
                    Features.Economy.KmhEconomyReset.QuiesceWait = had;
                    TreasuryStore.PurgeOwnerForTest(who);
                    Features.Economy.EconomyResetStore.Forget(who);
                    Features.Economy.KmhEconomyReset.ResetForTest();
                }
            });

            Check("Barrier: a mutating scheduler job is counted for its whole run", () =>
            {
                KmhScheduler.Loop loop = KmhScheduler.NewLoopForTest(TimeSpan.FromMilliseconds(20));
                var inJob = new ManualResetEventSlim(false);
                var release = new ManualResetEventSlim(false);
                int runs = 0;
                loop.Register("selftest-barrier-job", TimeSpan.FromHours(1),
                              () => { if (Interlocked.Increment(ref runs) == 1) { inJob.Set(); release.Wait(5000); } },
                              KmhJobKind.Mutating, TimeSpan.Zero);
                try
                {
                    loop.Start();
                    bool ran = inJob.Wait(5000);
                    bool waits = !KmhValueOps.WaitForIdle(TimeSpan.FromMilliseconds(200));
                    release.Set();
                    bool idle = KmhValueOps.WaitForIdle(TimeSpan.FromSeconds(2));
                    bool ok = ran && waits && idle;
                    return (ok, $"ran={ran}, barrierWaitedForIt={waits}, idleAfter={idle}");
                }
                finally { release.Set(); loop.StopAndDrain(TimeSpan.FromSeconds(2), park: false); }
            });

            Check("Barrier: an admin value command is counted while it runs, and a read-only one is not", () =>
            {
                int baseline = KmhValueOps.InFlight;
                int duringValue = -1, duringRead = -1;
                AdminCommands.KmhServerCommands.Dispatch(new[] { "cancel" }, true, "selftest", _ => duringValue = KmhValueOps.InFlight);
                AdminCommands.KmhServerCommands.Dispatch(new[] { "orphans" }, true, "selftest", _ => { if (duringRead < 0) duringRead = KmhValueOps.InFlight; });
                bool ok = duringValue == baseline + 1 && duringRead == baseline && KmhValueOps.InFlight == baseline;
                return (ok, $"baseline={baseline} duringCancel={duringValue} duringListing={duringRead} after={KmhValueOps.InFlight}");
            });

            return r;
        }

        private static int SafeCount(string folder)
        {
            try { return Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length; }
            catch { return -1; }
        }
    }
}
