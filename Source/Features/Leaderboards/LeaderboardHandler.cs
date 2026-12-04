using System.Collections.Generic;
using KMHServerAddon.SubProtocol;
using Newtonsoft.Json;

namespace KMHServerAddon.Features.Leaderboards
{
    // Every board, from the same engine the website and Discord read, so the game never ranks on its own.
    internal sealed class LeaderboardsSnapshot
    {
        // A window shows the top of each board; the website holds the rest.
        public const int RowsPerBoard = 50;

        [JsonProperty("season")]             public int    Season;
        [JsonProperty("season_started_utc")] public long   SeasonStartedUnix;
        [JsonProperty("generated_utc")]      public long   GeneratedUnix;
        [JsonProperty("boards")]             public List<LeaderboardBoardDto> Boards = new List<LeaderboardBoardDto>();
        // The website page Global last said shows these standings; blank while it shows none.
        [JsonProperty("page")]               public string Page = "";
    }

    internal static class LeaderboardHandler
    {
        public static void Register()
        {
            KmhRouter.RegisterHandler(KmhProtocol.Kind.LeaderboardsRequest, OnRequest);
        }

        // Identical for every caller, so one build per store read serves every request in that window.
        private static void OnRequest(ServerClient client, KmhEnvelope env) => KmhRouter.SendTo(client, KmhProtocol.Kind.LeaderboardsSnapshot, Cached());

        private static readonly object _snapLock = new object();
        private static object _snapFor;
        private static LeaderboardsSnapshot _snap;
        private static string _snapContent;
        internal static int BuildsForTest;

        // Standings that did not move keep the build they were first seen in: its time then reads "unchanged since", never
        // "just calculated", and its unchanged hash lets a client holding it be answered "unchanged" instead of every board.
        internal static LeaderboardsSnapshot Cached()
        {
            object inputs = LeaderboardEngine.Live();
            lock (_snapLock) if (_snap != null && ReferenceEquals(inputs, _snapFor)) return _snap;
            LeaderboardsSnapshot built = Build(out long builtAt);
            string content = JsonConvert.SerializeObject(built);
            lock (_snapLock)
            {
                _snapFor = inputs;
                if (_snap != null && content == _snapContent) return _snap;
                Stamp(built, builtAt);
                _snap = built; _snapContent = content;
                return built;
            }
        }

        // Built with no times in it, so two builds of the same standings compare equal; Cached stamps the one it keeps.
        internal static LeaderboardsSnapshot Build(out long builtAt)
        {
            System.Threading.Interlocked.Increment(ref BuildsForTest);
            builtAt = 0;
            var snap = new LeaderboardsSnapshot { Season = Seasons.SeasonStore.CurrentSeason, Page = Global.KmhGlobalService.LeaderboardPageFor("") };
            foreach (LeaderboardBoardDto b in LeaderboardEngine.BuildAll())
            {
                snap.SeasonStartedUnix = b.SeasonStartedUnix;
                builtAt = b.GeneratedUnix;
                var copy = new LeaderboardBoardDto
                {
                    Key = b.Key, Title = b.Title, Group = b.Group, Unit = b.Unit, Scope = b.Scope, Source = b.Source,
                    Description = b.Description, Season = b.Season, SeasonStartedUnix = b.SeasonStartedUnix, Total = b.Total,
                    Rows = b.Rows.Count > LeaderboardsSnapshot.RowsPerBoard ? b.Rows.GetRange(0, LeaderboardsSnapshot.RowsPerBoard) : b.Rows,
                };
                snap.Boards.Add(copy);
            }
            return snap;
        }

        private static void Stamp(LeaderboardsSnapshot s, long at)
        {
            s.GeneratedUnix = at;
            foreach (LeaderboardBoardDto b in s.Boards) b.GeneratedUnix = at;
        }
    }
}
