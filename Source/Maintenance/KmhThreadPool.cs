using System;
using System.IO;
using System.Threading;
using KMHServerAddon.Diagnostics;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Maintenance
{
    // RWT parks one pool worker in a blocking loop per connection; past the pool's minimum each join waits for .NET to add one.
    internal static class KmhThreadPool
    {
        internal const int Headroom = 64, Floor = 128, Ceiling = 2048, DefaultPlayers = 150;

        internal static int WorkersFor(int maxPlayers) => Math.Clamp(Math.Max(maxPlayers, 0) + Headroom, Floor, Ceiling);

        internal static int ConfiguredPlayers()
        {
            try
            {
                string path = Path.Combine(Master.MainPath ?? Directory.GetCurrentDirectory(), "Configs", "ServerConfig.json");
                return File.Exists(path) && (int?)JObject.Parse(File.ReadAllText(path))["MaxPlayers"] is int n && n > 0 ? n : DefaultPlayers;
            }
            catch (Exception) { return DefaultPlayers; }
        }

        internal static void Reserve(int maxPlayers)
        {
            ThreadPool.GetMinThreads(out int workers, out int io);
            int want = WorkersFor(maxPlayers);
            if (want <= workers) return;
            if (ThreadPool.SetMinThreads(want, io)) ServerLog.Info($"Thread pool: {want} workers ready without waiting (was {workers}) for up to {maxPlayers} players.");
            else ServerLog.Warn($"Thread pool: could not raise the ready workers from {workers} to {want}; joins can queue behind each other.");
        }
    }
}
