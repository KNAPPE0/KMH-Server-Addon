using System;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using HarmonyLib;

namespace KMHServerAddon.SubProtocol.Patches
{
    // RWT drops any packet of 16 MiB or more; a long-running modded colony's save outgrows it, and every upload then drops the player.
    [HarmonyPatch]
    internal static class Patch_Network_LargePackets
    {
        internal const int RwtCap = 16 * 1024 * 1024, Cap = 64 * 1024 * 1024;
        // RWT's own limit went from 16 to 32 MiB in 26.12.31.1; what it takes by itself still counts against the budget below.
        internal static readonly int OwnCap = ReadOwnCap();
        private static int ReadOwnCap()
        {
            FieldInfo f = AccessTools.Field(typeof(Network), "MaxPacketSizeBytes");
            return f?.IsStatic == true && f.GetValue(null) is int own && own > 0 ? own : RwtCap;
        }
        // A login with hundreds of mods is tens of KB; before login RWT would allocate up to 16 MiB for anyone who connects.
        internal const int PreLoginCap = 1024 * 1024;

        internal static MethodBase Target() => AccessTools.Method(typeof(Network), "CheckForPacketSize");
        private static bool Prepare() => Target() != null;
        private static MethodBase TargetMethod() => Target();

        // RWT allocates the whole packet as soon as this says yes, so all large reads at once share one budget.
        internal const long Budget = 128L * 1024 * 1024;
        internal const int BudgetWaitMs = 120_000;
        private static readonly object _gate = new object();
        private static long _inFlight;
        [ThreadStatic] private static long _mine;
        internal static long InFlight { get { lock (_gate) return _inFlight; } }

        [HarmonyPrefix]
        private static bool Prefix(object[] __args, ref bool __result)
        {
            byte[] head = __args?.OfType<byte[]>().FirstOrDefault();
            if (head == null || head.Length < 4) return true;
            int length = BitConverter.ToInt32(head, 0);
            if (length >= 0 && length <= PreLoginCap) return true;
            ServerClient client = __args.OfType<ServerClient>().FirstOrDefault();
            UserFile user = client?.GetData<UserFile>();
            if (length >= 0 && length < RwtCap && user != null) return true;
            if (length < 0 || RefusedBeforeLogin(length, user != null))
            {
                JoinDiagnostics.Record(client?.IP, user?.Username, length < 0 ? "dropped: a packet with a negative length" : "dropped: a packet over 1 MiB before login",
                                       length < 0 ? length.ToString() : $"{length / 1024} KiB");
                client?.Listener?.MarkForDisconnect();
                __result = false;
                return false;
            }
            if (Allows(length, user != null, KmhHandshakeHandler.ClientDeclares(client, KmhClientCapabilities.LargePackets)))
            {
                if (!Patch_Listener_ReadBudget.Active() || TryReserve(length, BudgetWaitMs))
                {
                    __result = true;
                    return false;
                }
                JoinDiagnostics.Record(client?.IP, user?.Username, "dropped: other large uploads held the server's packet budget",
                    $"{length / (1024 * 1024)} MiB waited {BudgetWaitMs / 1000} s with {InFlight / (1024 * 1024)} MiB being read");
                return true;
            }
            JoinDiagnostics.Record(client?.IP, user?.Username, "dropped by RimWorld Together: a packet over its size cap",
                $"{length / (1024 * 1024)} MiB" + (user == null ? " before login" : length >= Cap ? "" : " from a client older than Colony Nexus 1.4.0.1"));
            return true;
        }

        internal static bool RefusedBeforeLogin(int length, bool loggedIn) => !loggedIn && length > PreLoginCap;

        // Only a logged-in player whose client can read the save back.
        internal static bool Allows(int length, bool loggedIn, bool clientReadsLarge)
            => length >= RwtCap && length < Cap && loggedIn && (clientReadsLarge || length < OwnCap);

        // One read always fits; more wait until the ones before them finish, and give up after waitMs.
        internal static bool TryReserve(long bytes, int waitMs)
        {
            long deadline = Environment.TickCount64 + waitMs;
            lock (_gate)
            {
                while (_inFlight > 0 && _inFlight + bytes > Budget)
                {
                    long left = deadline - Environment.TickCount64;
                    if (left <= 0) return false;
                    System.Threading.Monitor.Wait(_gate, (int)Math.Min(left, int.MaxValue));
                }
                _inFlight += bytes;
                _mine += bytes;
                return true;
            }
        }

        // The listener thread's read, decrypt and handling are done: its share goes back.
        internal static void ReleaseMine()
        {
            if (_mine == 0) return;
            lock (_gate)
            {
                _inFlight -= _mine;
                _mine = 0;
                System.Threading.Monitor.PulseAll(_gate);
            }
        }
    }

    // The packet is read, decrypted and handled inside one Listener.Read, so its budget share ends with it, thrown or not.
    [HarmonyPatch]
    internal static class Patch_Listener_ReadBudget
    {
        private static Type Listener => AccessTools.TypeByName(typeof(Network).Namespace + ".Listener");
        internal static MethodBase Target() => Listener == null ? null : AccessTools.Method(Listener, "Read");
        private static bool Prepare() => Target() != null && Patch_Network_LargePackets.Target() != null;
        private static MethodBase TargetMethod() => Target();

        // A share is taken only when this finalizer is there to give it back.
        internal static bool Active()
        {
            MethodBase read = Target();
            return read != null && Harmony.GetPatchInfo(read)?.Finalizers.Any(p => p.PatchMethod.DeclaringType == typeof(Patch_Listener_ReadBudget)) == true;
        }

        [HarmonyFinalizer]
        private static void Finalizer() => Patch_Network_LargePackets.ReleaseMine();
    }

    // While RWT sends one long packet it reads nothing, so the player's silence then is not a dead link.
    [HarmonyPatch]
    internal static class Patch_Listener_LongWrite
    {
        private static readonly long LongWrite = Stopwatch.Frequency * 10;
        private static Type Listener => AccessTools.TypeByName(typeof(Network).Namespace + ".Listener");
        private static MethodInfo SetKa => Listener == null ? null : AccessTools.PropertySetter(Listener, "LastKAReceivedPacket");

        internal static MethodBase Target() => Listener == null ? null : AccessTools.Method(Listener, "Write");
        private static bool Prepare() => Target() != null && SetKa != null;
        private static MethodBase TargetMethod() => Target();

        [HarmonyPrefix]
        private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

        [HarmonyPostfix]
        private static void Postfix(object __instance, long __state)
        {
            if (Stopwatch.GetTimestamp() - __state < LongWrite) return;
            try { SetKa?.Invoke(__instance, new object[] { DateTime.Now }); } catch (Exception) { }
        }
    }

    // RWT reads a packet to its end with no timeout: a player lost mid-packet (no FIN, no RST) keeps a session that holds a
    // player slot and swallows gifts and payouts sent to that name.
    [HarmonyPatch]
    internal static class Patch_Listener_DeadLinks
    {
        internal const int DeadLinkMs = 90_000;
        private static Type Listener => AccessTools.TypeByName(typeof(Network).Namespace + ".Listener");

        internal static MethodBase Target()
            => Listener == null ? null : AccessTools.GetDeclaredConstructors(Listener).FirstOrDefault(c => c.GetParameters().Any(p => p.ParameterType == typeof(TcpClient)));
        private static bool Prepare() => Target() != null;
        private static MethodBase TargetMethod() => Target();

        [HarmonyPostfix]
        private static void Postfix(object[] __args)
        {
            foreach (object a in __args ?? Array.Empty<object>())
                if (a is TcpClient tcp) Arm(tcp);
        }

        internal static void Arm(TcpClient tcp)
        {
            try { tcp.ReceiveTimeout = DeadLinkMs; } catch (Exception) { }
            try
            {
                tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
                tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
                tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
            }
            catch (Exception) { }
        }
    }
}
