using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.Maintenance
{
    // A stop loses each player's play since their last upload; RWT's own force-save brings it in first.
    internal static class KmhPlayerSaves
    {
        internal const int StopWaitSeconds = 20;
        private static readonly ConcurrentDictionary<string, DateTime> _lastUpload = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        internal static void NoteUpload(string username)
        {
            if (!string.IsNullOrEmpty(username)) _lastUpload[username] = DateTime.UtcNow;
        }

        internal static bool UploadedSince(string username, DateTime since)
            => username != null && _lastUpload.TryGetValue(username, out DateTime t) && t >= since;

        // Every logged-in player is asked to save; the stop waits until each has uploaded or left, or the wait runs out.
        internal static (int Asked, int Saved) SaveAllBeforeStop(TimeSpan wait) => SaveAllBeforeStop(wait, RequestSave);

        internal static (int Asked, int Saved) SaveAllBeforeStop(TimeSpan wait, Func<ServerClient, bool> request)
        {
            DateTime asked = DateTime.UtcNow;
            List<(ServerClient Client, string User)> players;
            try { players = Network.ServerClients.Keys.Select(c => (c, c.GetData<UserFile>()?.Username)).Where(p => p.Item2 != null).ToList(); }
            catch (Exception ex) { ServerLog.Warn($"Shutdown: could not list players to save: {ex.Message}"); return (0, 0); }
            players = players.Where(p => request(p.Client)).ToList();
            if (players.Count == 0) return (0, 0);
            ServerLog.Info($"Shutdown: asked {players.Count} player(s) to save before the stop.");
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < wait && players.Any(p => Network.ServerClients.ContainsKey(p.Client) && !UploadedSince(p.User, asked)))
                Thread.Sleep(250);
            var missing = players.Where(p => !UploadedSince(p.User, asked)).Select(p => p.User).ToList();
            ServerLog.Info($"Shutdown: {players.Count - missing.Count} of {players.Count} player save(s) in after {sw.Elapsed.TotalSeconds:0.0}s"
                         + (missing.Count == 0 ? "." : $"; not in: {string.Join(", ", missing)}."));
            return (players.Count, players.Count - missing.Count);
        }

        private static bool RequestSave(ServerClient client)
        {
            try
            {
                object pkt = ForceSavePacket();
                if (pkt == null) return false;
                client.Listener.EnqueuePacket((PacketHeader)Enum.Parse(typeof(PacketHeader), "Console"), pkt);
                return true;
            }
            catch (Exception ex) { ServerLog.Warn($"Shutdown: save request failed: {ex.Message}"); }
            return false;
        }

        // By name: RWT renumbers headers and reshapes packets between builds, and the compile-time copy is older than production.
        internal static object ForceSavePacket()
        {
            Type cmd = typeof(Listener).Assembly.GetType("RTNetwork.Packets.PKT_Command");
            PropertyInfo mode = cmd == null ? null : AccessTools.Property(cmd, "Mode");
            if (mode == null || !mode.PropertyType.IsEnum || !Enum.IsDefined(mode.PropertyType, "ForceSave")) return null;
            object pkt = Activator.CreateInstance(cmd);
            mode.SetValue(pkt, Enum.Parse(mode.PropertyType, "ForceSave"));
            return pkt;
        }

        // Handed to the upload's postfix on the same thread: both saves' clocks are read here, where the bytes already are.
        [ThreadStatic] private static Features.PlayerStats.KmhGameplayEvidence.SaveClock? _replacedClock, _writtenClock;
        [ThreadStatic] private static bool _written;

        internal static bool TakeWrittenClocks(out Features.PlayerStats.KmhGameplayEvidence.SaveClock? replaced,
                                               out Features.PlayerStats.KmhGameplayEvidence.SaveClock? written)
        {
            replaced = _replacedClock;
            written = _writtenClock;
            bool had = _written;
            _written = false;
            _replacedClock = _writtenClock = null;
            return had;
        }

        // RWT overwrites the save in place: a full disk or a stop mid-write leaves the player a truncated save.
        internal static void WriteAtomically(string path, byte[] bytes)
        {
            var replaced = Features.PlayerStats.KmhGameplayEvidence.ReadClock(path);
            string tmp = Path.Combine(Path.GetDirectoryName(path) ?? ".", "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".kmh-upload");
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                Swap(tmp, path);
                _replacedClock = replaced;
                _writtenClock = Features.PlayerStats.KmhGameplayEvidence.ReadClock(bytes);
                _written = true;
            }
            catch
            {
                try { File.Delete(tmp); } catch (Exception) { }
                throw;
            }
        }

        private static void Swap(string tmp, string path)
        {
            for (int attempt = 1; ; attempt++)
            {
                try { File.Move(tmp, path, true); return; }
                // RWT reads the save to send it at a login; Windows refuses to replace it until that read ends.
                catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && attempt < 12 && OperatingSystem.IsWindows()) { System.Threading.Thread.Sleep(10 * attempt); }
            }
        }

        // From 26.12.31.1 RWT gathers the parts in a .temp file, deletes the save and only then renames; a stop in between loses it.
        internal static void PutInPlace(string tmp, string path)
        {
            using (var fs = new FileStream(tmp, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) fs.Flush(true);
            var replaced = Features.PlayerStats.KmhGameplayEvidence.ReadClock(File.Exists(path) ? path : Path.ChangeExtension(path, ".json"));
            Swap(tmp, path);
            _replacedClock = replaced;
            _writtenClock = Features.PlayerStats.KmhGameplayEvidence.ReadClock(path);
            _written = true;
        }

        internal static void DropOld(string path) { if (!path.EndsWith(".rws", StringComparison.Ordinal)) File.Delete(path); }
    }

    [HarmonyPatch]
    internal static class Patch_PM_Saves_ReceiveSave
    {
        internal static MethodBase Target()
        {
            Type saves = typeof(PM_Login).Assembly.GetType(typeof(PM_Login).Namespace + ".PM_Saves");
            return saves == null ? null : AccessTools.Method(saves, "ReceiveSaveFromClient");
        }

        private static readonly MethodInfo Write = AccessTools.Method(typeof(File), nameof(File.WriteAllBytes), new[] { typeof(string), typeof(byte[]) });
        private static readonly MethodInfo Atomic = AccessTools.Method(typeof(KmhPlayerSaves), nameof(KmhPlayerSaves.WriteAtomically));
        private static readonly MethodInfo Move = AccessTools.Method(typeof(File), nameof(File.Move), new[] { typeof(string), typeof(string) });
        private static readonly MethodInfo Delete = AccessTools.Method(typeof(File), nameof(File.Delete), new[] { typeof(string) });
        internal static int Replaced;

        private static bool Prepare() => Target() != null;
        private static MethodBase TargetMethod() => Target();

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            foreach (CodeInstruction ci in code)
            {
                if (ci.Calls(Write)) { ci.opcode = OpCodes.Call; ci.operand = Atomic; Replaced++; }
                else if (ci.Calls(Move)) { ci.operand = AccessTools.Method(typeof(KmhPlayerSaves), nameof(KmhPlayerSaves.PutInPlace)); Replaced++; }
                else if (ci.Calls(Delete)) ci.operand = AccessTools.Method(typeof(KmhPlayerSaves), nameof(KmhPlayerSaves.DropOld));
                yield return ci;
            }
        }

        // Until this upload lands the session's latest save is not on disk, so an older one cannot back a confirmation.
        [HarmonyPrefix]
        private static void Prefix(ServerClient client)
        {
            KmhPlayerSaves.TakeWrittenClocks(out _, out _);
#if RWT_RT
            Features.Transfers.KmhRwtTransfers.UploadStarted(client);
#endif
        }

        [HarmonyPostfix]
        private static void Postfix(ServerClient client, object[] __args)
        {
#if RWT_RT
            if (!KmhSplitSaves.Finishes(__args)) return;
#endif
            string user = client?.GetData<UserFile>()?.Username;
            KmhPlayerSaves.NoteUpload(user);
            bool landed = KmhPlayerSaves.TakeWrittenClocks(out var replaced, out var written);
            if (landed) Features.PlayerStats.KmhGameplayEvidence.NoteSave(client, replaced, written, DateTime.UtcNow.Ticks);
#if RWT_RT
            // Only a save on disk backs a confirmation; without the swapped write there is no telling, so any counts.
            if (landed || Replaced == 0) Features.Transfers.KmhRwtTransfers.OnSaved(user, client);
            Features.Transfers.KmhRwtTransfers.ServerCopyLoaded(user, client);
            SubProtocol.Patches.Patch_PM_Transfers_Journal.OnSenderSaved(client);
            SubProtocol.Patches.KmhRwtMarket.OnSaved(client);
#endif
        }
    }
}
