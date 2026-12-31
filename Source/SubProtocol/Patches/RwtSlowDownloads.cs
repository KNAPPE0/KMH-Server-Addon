#if RWT_RT
using System;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.SubProtocol.Patches
{
    // RWT drops a player it has not heard from for a while, and a player still downloading a big save has nothing to say.
    internal static class RwtSlowDownloads
    {
        internal const int Large = 256 * 1024, BytesPerSecond = 8 * 1024, MaxSeconds = 900;

        private sealed class Until { public long Tick; public int Pending; }
        private static readonly ConditionalWeakTable<object, Until> Links = new ConditionalWeakTable<object, Until>();
        private static PropertyInfo _queue, _value, _contents;

        internal static void Install(Harmony harmony)
        {
            Type packet = AccessTools.TypeByName("RTNetwork.Packets.PKT_Base");
            _queue = AccessTools.Property(typeof(Listener), "PacketQueue");
            _value = _queue?.PropertyType.GetGenericArguments()[0].GetProperty("Value");
            _contents = packet == null ? null : AccessTools.Property(packet, "Contents");
            MethodInfo write = AccessTools.Method(typeof(Listener), "Write"), check = AccessTools.Method(typeof(Listener), "CheckKAFlag");
            if (_value == null || _contents == null || write == null || check == null)
            {
                ServerLog.Verbose("Slow downloads: this RWT keeps its connections differently; its own time limit stands.");
                return;
            }
            harmony.Patch(write, prefix: Hook(nameof(BeforeWrite)), postfix: Hook(nameof(AfterWrite)));
            harmony.Patch(check, prefix: Hook(nameof(BeforeCheck)));
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(RwtSlowDownloads).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static));

        private static void BeforeWrite(object __instance)
        {
            long bytes = 0;
            foreach (object entry in (IEnumerable)_queue.GetValue(__instance)) bytes += ((byte[])_contents.GetValue(_value.GetValue(entry)))?.Length ?? 0;
            if (bytes >= Large) Links.GetOrCreateValue(__instance).Pending = SecondsFor(bytes);
        }

        private static void AfterWrite(object __instance)
        {
            if (!Links.TryGetValue(__instance, out Until u) || u.Pending == 0) return;
            u.Tick = Environment.TickCount64 + u.Pending * 1000L;
            u.Pending = 0;
        }

        private static bool BeforeCheck(object __instance) => !Links.TryGetValue(__instance, out Until u) || Environment.TickCount64 >= u.Tick;

        internal static int SecondsFor(long bytes) => (int)Math.Min(MaxSeconds, Math.Max(60, bytes / BytesPerSecond));
    }
}
#endif
