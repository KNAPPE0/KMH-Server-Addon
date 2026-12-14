using System;
using System.Collections.Generic;
using System.IO;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Persistence;
using Newtonsoft.Json;

namespace KMHServerAddon.Features.Discord
{
    internal class DiscordConfig
    {
        // 2 made trusting Discord's Administrator flag an explicit setting; a v1 file keeps trusting it.
        internal const int CurrentSchema = 2;

        public int              SchemaVersion   { get; set; } = CurrentSchema;
        public bool             Enabled         { get; set; } = true;
        // The /kmh link code flow, for players without a verified Colony Nexus Discord link; off leaves only that link.
        public bool             LegacyCodeLinking { get; set; } = true;
        public BotSettings      Bot             { get; set; } = new BotSettings();
        public BrandingSettings Branding        { get; set; } = new BrandingSettings();
        public ChannelSettings  Channels        { get; set; } = new ChannelSettings();
        public RoleSettings     Roles           { get; set; } = new RoleSettings();
        public EventSettings    Events          { get; set; } = new EventSettings();
        public LiveSettings     Live            { get; set; } = new LiveSettings();
        public ConsoleSettings  Console         { get; set; } = new ConsoleSettings();
        public KmhChatSettings  KmhChat         { get; set; } = new KmhChatSettings();
        public WorldChatSettings WorldChat      { get; set; } = new WorldChatSettings();
        public CoordinatorSettings Coordinator  { get; set; } = new CoordinatorSettings();

        internal class BotSettings
        {
            public string Token            { get; set; } = "";
            public string GuildId          { get; set; } = "";
            public bool   UseSlashCommands { get; set; } = true;
            // For a channel holding several KMH bots, so they do not all answer the same text command.
            public bool   RequireMention   { get; set; } = false;
        }

        internal class BrandingSettings
        {
            public string DisplayName   { get; set; } = "Colony Nexus Server";
            public string EmbedColorHex { get; set; } = "#C88A2A";
        }

        // Blank turns that feed off.
        internal class ChannelSettings
        {
            public string Chat          { get; set; } = "";
            public string Announcements { get; set; } = "";
            public string Leaderboard   { get; set; } = "";
            public string Marketplace   { get; set; } = "";
            public string SiteEvents    { get; set; } = "";
            public string Admin         { get; set; } = "";
            public string Commands      { get; set; } = "";
        }

        internal class RoleSettings
        {
            public string[] Moderators    { get; set; } = Array.Empty<string>();
            public string[] ConsoleAccess { get; set; } = Array.Empty<string>();

            // Anyone with Administrator in the configured Discord counts as a moderator; the owner's explicit choice.
            public bool     TrustGuildAdministrators { get; set; } = false;

            // Needs Manage Roles, and the bot's own role sitting above the roles it creates.
            public bool     SyncGuildRoles { get; set; } = false;
        }

        internal class EventSettings
        {
            public bool Server      { get; set; } = true;
            public bool Marketplace { get; set; } = true;
            public bool Sites       { get; set; } = true;
            public bool Reports     { get; set; } = true;
            public bool Status      { get; set; } = true;
            public bool Alerts      { get; set; } = true;
            public bool AlertsPingModerators { get; set; } = false;
        }

        // Messages edited in place; each one is finished, and a new one started, when the day turns over.
        internal class LiveSettings
        {
            public int      DayStartsAtUtcHour        { get; set; } = 0;
            public int      LeaderboardEveryMinutes   { get; set; } = 15;
            public int      LeaderboardRolloverHours  { get; set; } = 24;
            // "auto" is the board the website opens on, "guilds" the guild board; any leaderboard key works too.
            public string[] LeaderboardBoards         { get; set; } = { "auto", "guilds" };
            public int      MarketBoardEveryMinutes   { get; set; } = 10;
        }

        internal class ConsoleSettings
        {
            public bool Allow       { get; set; } = false;
            public bool RequireRole { get; set; } = true;
            public bool LiveFeed    { get; set; } = true;
        }

        // With this on the server opens no gateway of its own and takes its channel ids from the coordinator.
        internal class CoordinatorSettings
        {
            public bool   Enabled { get; set; }
            public string Url     { get; set; } = "";
        }

        // Separate from the RWT-chat bridge on Channels.Chat; blank turns this one off.
        internal class KmhChatSettings
        {
            public string Channel     { get; set; } = "";
            public bool   ToDiscord   { get; set; } = true;
            public bool   FromDiscord { get; set; } = true;

            // Off by default: other bots spam the game, and two bridges relaying each other echo in an unbounded loop.
            public bool   RelayBots   { get; set; } = false;
        }

        // Cross-server world chat, owned by Global rather than by this server. Blank turns it off.
        internal class WorldChatSettings
        {
            public string Channel     { get; set; } = "";
            public bool   ToDiscord   { get; set; } = true;
            public bool   FromDiscord { get; set; } = true;

            // Never defaults on: world chat reaches every KMH server, far beyond the guild whose owner enabled it.
            public bool   RelayBots   { get; set; } = false;

            // In-game chat of players not signed in to Global is carried to world chat as well; signed-in players post there themselves.
            public bool   RelayInGame { get; set; } = false;
        }

        [JsonIgnore] public bool CoordinatorMode => Coordinator?.Enabled == true;

        // KMH_DISCORD_BOT_TOKEN wins over the file, so a secret need never be stored in a shareable config.
        // Coordinator mode ignores the local token entirely: that is the guard against two live bot sessions.
        [JsonIgnore] public bool   IsEnabled     => Enabled && (CoordinatorMode || !string.IsNullOrWhiteSpace(BotToken));
        [JsonIgnore] public string BotToken      => CoordinatorMode ? "" : DiscordTokenSource.Resolve(Bot?.Token);
        [JsonIgnore] public string CommandPrefix => "!";
        [JsonIgnore] public bool   RequireMentionForCommands => Bot?.RequireMention ?? false;
        [JsonIgnore] public bool   SyncGuildRolesOn          => Roles?.SyncGuildRoles ?? false;
        // An install that ran an older build trusted every Administrator, so its unmigrated v1 file still does; nothing else.
        [JsonIgnore] public bool   TrustGuildAdministratorsOn
            => (Roles?.TrustGuildAdministrators ?? false) || (SchemaVersion < CurrentSchema && PredatingInstall);

        [JsonIgnore] public ulong[] AllowedGuildIds
        {
            get { ulong g = ParseId(Bot?.GuildId); return g != 0 ? new[] { g } : Array.Empty<ulong>(); }
        }

        [JsonIgnore] public ulong ChatBridgeChannelId      => Chan(Kmh.Discord.Wire.KmhChannelRole.Chat, Channels?.Chat);
        [JsonIgnore] public ulong KmhChatChannelId         => Chan(Kmh.Discord.Wire.KmhChannelRole.KmhChat, KmhChat?.Channel);
        // Global runs world chat on the official channel itself, so a server's own world-chat bridge stays off there.
        [JsonIgnore] public ulong WorldChatChannelId
        {
            get { ulong c = Chan(Kmh.Discord.Wire.KmhChannelRole.WorldChat, WorldChat?.Channel); return KmhOfficialRelay.Is(c) ? 0 : c; }
        }
        [JsonIgnore] public bool  WorldChatOnOfficialRelay => KmhOfficialRelay.Is(Chan(Kmh.Discord.Wire.KmhChannelRole.WorldChat, WorldChat?.Channel));
        [JsonIgnore] public bool  KmhChatToDiscordOn       => KmhChat?.ToDiscord ?? true;
        [JsonIgnore] public bool  KmhChatFromDiscordOn     => KmhChat?.FromDiscord ?? true;
        [JsonIgnore] public bool  KmhChatRelayBotsOn       => KmhChat?.RelayBots ?? false;
        [JsonIgnore] public bool  WorldChatToDiscordOn     => WorldChat?.ToDiscord ?? true;
        [JsonIgnore] public bool  WorldChatFromDiscordOn   => WorldChat?.FromDiscord ?? true;
        [JsonIgnore] public bool  WorldChatRelayBotsOn     => WorldChat?.RelayBots ?? false;
        // Chat already posted into the official channel by this server reaches Global Chat there; relaying it too doubled it.
        [JsonIgnore] public bool  WorldChatRelayInGameOn   => (WorldChat?.RelayInGame ?? false) && !WorldChatOnOfficialRelay
                                                              && !KmhOfficialRelay.Is(KmhChatChannelId) && !KmhOfficialRelay.Is(ChatBridgeChannelId);
        [JsonIgnore] public ulong AnnouncementsChannelId   => Chan(Kmh.Discord.Wire.KmhChannelRole.Announcements, Channels?.Announcements);
        [JsonIgnore] public ulong PlayerAnnounceChannelId  => AnnouncementsChannelId;
        [JsonIgnore] public ulong LinkAnnounceChannelId    => AnnouncementsChannelId;
        [JsonIgnore] public ulong LeaderboardChannelId     => Chan(Kmh.Discord.Wire.KmhChannelRole.Leaderboard, Channels?.Leaderboard);
        [JsonIgnore] public ulong MarketplaceChannelId     => Chan(Kmh.Discord.Wire.KmhChannelRole.Marketplace, Channels?.Marketplace);
        [JsonIgnore] public ulong ShowcaseChannelId        => MarketplaceChannelId;
        [JsonIgnore] public ulong WtbChannelId             => MarketplaceChannelId;
        [JsonIgnore] public ulong EffectiveWtbChannelId    => WtbChannelId;
        [JsonIgnore] public ulong SiteEventsChannelId      => Chan(Kmh.Discord.Wire.KmhChannelRole.SiteEvents, Channels?.SiteEvents);
        [JsonIgnore] public ulong AdminChannelId           => Chan(Kmh.Discord.Wire.KmhChannelRole.Admin, Channels?.Admin);
        [JsonIgnore] public ulong ConsoleCommandsChannelId => AdminChannelId;
        [JsonIgnore] public ulong CommandsChannelId        => Chan(Kmh.Discord.Wire.KmhChannelRole.Commands, Channels?.Commands);

        // In coordinator mode the fleet's channel map is authoritative, so an owner never writes ids here twice.
        private static ulong Chan(string role, string configured)
        {
            if (DiscordCoordinatorLink.Active
             && DiscordCoordinatorLink.Channels.TryGetValue(role, out ulong fromFleet)) return fromFleet;
            return ParseId(configured);
        }

        // A channel id belongs to exactly one Discord server, so a command sent in one of these came from ours.
        public bool IsOwnChannel(ulong channelId)
        {
            if (channelId == 0) return false;
            foreach (ulong c in new[] { ChatBridgeChannelId, KmhChatChannelId, WorldChatChannelId, AnnouncementsChannelId,
                                        LeaderboardChannelId, MarketplaceChannelId, SiteEventsChannelId, AdminChannelId,
                                        CommandsChannelId })
                if (c == channelId) return true;
            return false;
        }

        // Role names are not unique and anyone with Manage Roles can make one, so only numeric ids count.
        internal static List<string> NamedRoleEntries(RoleSettings roles)
        {
            List<string> named = new List<string>();
            if (roles == null) return named;
            foreach (string[] list in new[] { roles.Moderators, roles.ConsoleAccess })
                foreach (string s in list ?? Array.Empty<string>())
                    if (!string.IsNullOrWhiteSpace(s) && ParseId(s) == 0) named.Add(s.Trim());
            return named;
        }

        // Falls back to the configured KMH channels rather than anywhere, so commands never run in an unrelated channel.
        public bool CommandsAllowedIn(ulong channelId, bool isDm)
        {
            if (isDm) return true;
            if (CommandsChannelId != 0) return channelId == CommandsChannelId;
            return channelId != 0 && (channelId == MarketplaceChannelId
                                   || channelId == LeaderboardChannelId
                                   || channelId == AdminChannelId
                                   || channelId == ChatBridgeChannelId
                                   || channelId == AnnouncementsChannelId
                                   || channelId == SiteEventsChannelId);
        }

        [JsonIgnore] public bool PostServerEvents      => Events?.Server      ?? true;
        [JsonIgnore] public bool PostMarketplaceEvents => Events?.Marketplace ?? true;
        [JsonIgnore] public bool PostSiteEvents        => Events?.Sites       ?? true;
        [JsonIgnore] public bool PostReportEvents      => Events?.Reports     ?? true;
        [JsonIgnore] public bool PostStatus            => (Events?.Status ?? true) && AdminChannelId != 0;
        [JsonIgnore] public bool PostAlerts            => (Events?.Alerts ?? true) && AdminChannelId != 0;
        [JsonIgnore] public bool AlertPingModerators   => Events?.AlertsPingModerators ?? false;

        [JsonIgnore] public bool AllowConsoleCommands => Console?.Allow       ?? false;
        [JsonIgnore] public bool RequireConsoleRole   => Console?.RequireRole ?? true;

        // Also requires an Admin channel, since there is nowhere to stream a feed without one.
        [JsonIgnore] public bool ConsoleLiveFeed      => (Console?.LiveFeed ?? true) && AdminChannelId != 0;

        // Under one minute (or no boards) turns it off; the upper bounds stop a typo parking it for a year.
        [JsonIgnore] public int LeaderboardIntervalMinutes   => Math.Min(Live?.LeaderboardEveryMinutes ?? 15, 1440);
        [JsonIgnore] public int LeaderboardRolloverHours     => Math.Clamp(Live?.LeaderboardRolloverHours ?? 24, 1, 168);
        [JsonIgnore] public int LiveDayStartUtcHour          => Math.Clamp(Live?.DayStartsAtUtcHour ?? 0, 0, 23);
        [JsonIgnore] public int MarketBoardIntervalMinutes   => Math.Min(Live?.MarketBoardEveryMinutes ?? 10, 1440);
        [JsonIgnore] public string[] LiveLeaderboardBoards
        {
            get
            {
                var keys = new List<string>();
                foreach (string s in Live?.LeaderboardBoards ?? Array.Empty<string>())
                {
                    string k = (s ?? "").Trim().ToLowerInvariant();
                    if (k.Length > 0 && k.Length <= 40 && !keys.Contains(k) && keys.Count < 4) keys.Add(k);
                }
                return keys.ToArray();
            }
        }

        // Fixed rather than configurable, to keep the owner-facing file short.
        [JsonIgnore] public int LeaderboardTopCount          => 10;
        [JsonIgnore] public int ShowcaseSweepIntervalMinutes => 30;

        internal static ulong ParseId(string s)
            => ulong.TryParse((s ?? "").Trim(), out ulong v) ? v : 0UL;

        public static DiscordConfig LoadOrDefault()
        {
            // It holds the bot token: owner-only like the signing key, or every account on the machine could read it.
            if (File.Exists(KmhDataPaths.DiscordConfigFile)) Global.KmhServerKey.Restrict(KmhDataPaths.DiscordConfigFile);
            if (JsonFileStore.TryLoad(KmhDataPaths.DiscordConfigFile, out DiscordConfig cfg) && cfg != null)
            {
                // An old file may predate the key; without it, it is v1, never the current schema's defaults.
                if (!JsonFileStore.FileHasKey(KmhDataPaths.DiscordConfigFile, nameof(SchemaVersion))) cfg.SchemaVersion = 1;
                return cfg;
            }
            return new DiscordConfig();
        }

        // The config schema whose migration step decides Administrator trust; fixed, so a later schema never moves it.
        internal const int TrustDecidedAtSchema = 8;

        // Decided once per boot; only an install that ran under the old rule had every Administrator trusted.
        internal static bool PredatingInstall { get; set; }

        // From the config-schema stamp, which rises only after every config migration succeeded and not with the build
        // stamp each boot refreshes. A fresh install starts at the current schema; pre-stamp data at 0.
        internal static bool InstallPredates(int stampedConfigSchema, bool stampUnreadable)
            => stampUnreadable || stampedConfigSchema < TrustDecidedAtSchema;

        // Runs before the boot backfill, which would write the new default (off) into an existing file and silently
        // end the Administrator trust its owner had. False while the file is still v1, so the backfill leaves it alone.
        internal static bool MigrateSchema()
        {
            PredatingInstall = InstallPredates(KmhDataMeta.AppliedConfigSchema, KmhDataMeta.IdentityUnreadable);
            return MigrateSchemaIn(KmhDataPaths.DiscordConfigFile, () =>
                   Persistence.KmhDataBackup.TryCreate("premigration-discord-v1", out string dir, out _)
                   && Persistence.KmhDataBackup.Verify(dir, out _), PredatingInstall, KmhDataMeta.IdentityUnreadable);
        }

        // Config schema 8's step: the stamp cannot pass it while a DiscordConfig.json that loads is undecided, so a failed
        // first upgrade is decided again, as an older install, on the next start. The migration's own backup covers it.
        internal static (int, string) DecideTrustStep(List<string> report) => DecideTrustStepIn(KmhDataPaths.DiscordConfigFile, PredatingInstall, report);

        internal static (int, string) DecideTrustStepIn(string path, bool predatingInstall, List<string> report)
        {
            if (!File.Exists(path)) return (0, null);
            string json;
            try { json = File.ReadAllText(path); }
            catch (Exception ex) { return (0, $"DiscordConfig.json could not be read ({ex.GetType().Name})"); }
            // The owner's file to fix: reported and left alone, deciding nothing, so it grants nothing; the upgrade goes on.
            if (Unloadable(json) is string why)
            {
                UnloadableAtUpgrade = why;
                string text = $"DiscordConfig.json does not load ({why}) and was left as it is. Discord runs on its defaults, and Discord "
                            + "Administrators are moderators only if Roles.TrustGuildAdministrators is set to true once it loads: "
                            + "a repaired file without that key gets false, the safe default";
                ServerLog.Warn("Discord config: " + text + ".");
                report.Add(text);
                return (0, null);
            }
            Newtonsoft.Json.Linq.JObject o = Newtonsoft.Json.Linq.JObject.Parse(json);
            if (o["SchemaVersion"]?.Type == Newtonsoft.Json.Linq.JTokenType.Integer && (int)o["SchemaVersion"] >= CurrentSchema) return (0, null);
            if (!MigrateSchemaIn(path, () => true, predatingInstall))
                return (0, "DiscordConfig.json could not be upgraded to schema 2, so its Administrator trust is decided at the next start");
            report.Add($"DiscordConfig.json: Roles.TrustGuildAdministrators decided once, for an install {(predatingInstall ? "that ran an older build" : "new to this build")}");
            return (1, null);
        }

        // Why the schema 8 step found DiscordConfig.json unloadable this boot, for the doctor; null when it loaded.
        internal static string UnloadableAtUpgrade { get; set; }

        // Set the boot a schema 1 file reaches an install past its trust decision (repaired after it did not load, or copied
        // in): it gets the safe default, false, and the owner is told, since an older server may have relied on true.
        internal static string TrustOffByDefault { get; set; }

        internal const string SafeDefaultText =
            "DiscordConfig.json was upgraded to schema 2 after this install's one-time Administrator decision (it did not load "
          + "then, or was copied in from elsewhere), so Roles.TrustGuildAdministrators was written as false, the safe default: "
          + "Discord Administrators are NOT moderators here, only Roles.Moderators. If they should be, set it to true and restart";

        // Null when the file loads as this type. By position only: an exception's own text can quote a value, the token too.
        internal static string Unloadable(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return "the file is empty";
            try { return JsonFileStore.FromJson<DiscordConfig>(json) == null ? "the file holds no settings" : null; }
            catch (JsonReaderException ex) { return At(ex.Path, ex.LineNumber, ex.LinePosition); }
            catch (JsonSerializationException ex) { return At(ex.Path, ex.LineNumber, ex.LinePosition); }
            catch (Exception ex) { return ex.GetType().Name; }
        }

        private static string At(string path, int line, int position)
            => $"at {(string.IsNullOrEmpty(path) ? "the top" : path)}, line {line}, position {position}";

        // Adds the trust only where the key is missing and the install predates it; an explicit value is never changed.
        internal static bool MigrateSchemaIn(string path, Func<bool> backup, bool predatingInstall, bool stampUnreadable = false)
        {
            if (!File.Exists(path)) return true;
            // An unreadable stamp proves no age either way, so the file waits for a readable one rather than being decided.
            if (stampUnreadable) return false;
            string json;
            try { json = File.ReadAllText(path); }
            catch (Exception ex)
            {
                ServerLog.Warn($"Discord config: DiscordConfig.json could not be read for its schema upgrade ({ex.GetType().Name}); it is left as it is.");
                return false;
            }
            // A decision written into a file nothing loads would take effect the day it is repaired.
            if (Unloadable(json) is string why)
            {
                ServerLog.Warn($"Discord config: DiscordConfig.json does not load ({why}); it is left as it is, with no Administrator trust decided.");
                return false;
            }
            Newtonsoft.Json.Linq.JObject o = Newtonsoft.Json.Linq.JObject.Parse(json);
            int schema = o["SchemaVersion"]?.Type == Newtonsoft.Json.Linq.JTokenType.Integer ? (int)o["SchemaVersion"] : 1;
            if (schema >= CurrentSchema) return true;

            if (backup == null || !backup())
            {
                ServerLog.Error("Discord config: REFUSING to upgrade DiscordConfig.json to schema 2 - no backup could be taken first. "
                              + "Nothing changed; it is upgraded on a later start.");
                return false;
            }
            if (!(o["Roles"] is Newtonsoft.Json.Linq.JObject roles)) o["Roles"] = roles = new Newtonsoft.Json.Linq.JObject();
            bool added = roles["TrustGuildAdministrators"] == null && predatingInstall;
            bool safeDefault = roles["TrustGuildAdministrators"] == null && !predatingInstall;
            if (roles["TrustGuildAdministrators"] == null) roles["TrustGuildAdministrators"] = predatingInstall;
            o["SchemaVersion"] = CurrentSchema;
            if (!JsonFileStore.Save(path, o))
            {
                ServerLog.Error("Discord config: DiscordConfig.json could not be written for its schema upgrade; it stays at schema 1.");
                return false;
            }
            Global.KmhServerKey.Restrict(path);
            if (safeDefault)
            {
                TrustOffByDefault = SafeDefaultText;
                ServerLog.Warn("Discord config: " + SafeDefaultText + ".");
                return true;
            }
            ServerLog.Info(added
                ? "Discord config: upgraded to schema 2. Roles.TrustGuildAdministrators is true, so Discord Administrators stay moderators "
                + "as before - set it to false to rely on Roles.Moderators only."
                : $"Discord config: upgraded to schema 2; Roles.TrustGuildAdministrators is {roles["TrustGuildAdministrators"]}.");
            return true;
        }

        public static void EnsureGenerated()
        {
            string path = KmhDataPaths.DiscordConfigFile;
            if (File.Exists(path)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                JsonFileStore.Save(path, BuildDefaultFile());
            }
            catch (Exception ex) { ServerLog.Warn($"Could not generate DiscordConfig.json: {ex.Message}"); }
        }

        // Built from the type: a hand-written literal falls behind silently, and a fresh install ships a stale config.
        internal static Newtonsoft.Json.Linq.JObject BuildDefaultFile()
        {
            var file = Newtonsoft.Json.Linq.JObject.FromObject(new DiscordConfig());
            file.AddFirst(new Newtonsoft.Json.Linq.JProperty("_readme", Readme));
            return file;
        }

        private const string Readme =
            "Paste your bot Token, set GuildId to your Discord server id (right-click the server with Developer Mode "
          + "on -> Copy ID), then fill in the channel ids you want each feed to post to (blank = off). Admin actions, "
          + "console logs and /kmh console input all use the Admin channel. KmhChat bridges the Colony Nexus chat and is "
          + "separate from Channels.Chat, which bridges RWT chat. Roles.Moderators and Roles.ConsoleAccess take role "
          + "ids, not names. Roles.TrustGuildAdministrators makes everyone with Discord's Administrator permission in "
          + "your Discord a moderator as well; leave it false to rely on Roles.Moderators. Players link Discord once on "
          + "their Colony Nexus Account page and accept it on this server when they join; LegacyCodeLinking keeps the "
          + "older /kmh link code working beside that. The leaderboard image, the market board, the activity logs and "
          + "the Admin status are single messages edited live, and each starts afresh when the day turns over at "
          + "Live.DayStartsAtUtcHour (UTC). 'kmh doctor' checks every id here against your Discord and 'kmh discord test' "
          + "posts a test line. Restart the server after editing.";
    }
}
