using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using KMHServerAddon.AdminCommands;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.Features.Discord
{
    // What the owner can see without reading the log: is the bot really there, and does every id in the file resolve.
    internal static class DiscordHealth
    {
        // Read from Discord once connected; null until then, so an unknown is never reported as "missing".
        private static ApplicationFlags? _flags;
        private static int _lastCloseCode;
        private static long _startedTicks;

        internal const int CloseDisallowedIntents = 4014, CloseAuthenticationFailed = 4004;
        // The boot summary runs seconds after the bot starts, which is not long enough to call a slow login a fault.
        internal static readonly TimeSpan ConnectGrace = TimeSpan.FromSeconds(90);

        internal static void OnStart()
        {
            _startedTicks = DateTime.UtcNow.Ticks;
            _lastCloseCode = 0;
            _flags = null;
        }

        private static bool Starting => DateTime.UtcNow.Ticks - _startedTicks < ConnectGrace.Ticks;

        internal static void OnReady(DiscordSocketClient client)
        {
            _lastCloseCode = 0;
            if (client == null) return;
            Task.Run(async () =>
            {
                try { _flags = (await client.GetApplicationInfoAsync().ConfigureAwait(false))?.Flags; }
                catch (Exception ex) { ServerLog.Verbose($"Discord: could not read the application's settings ({ex.GetType().Name})."); }
            });
        }

        internal static Task OnDisconnected(Exception ex)
        {
            if (ex is global::Discord.Net.WebSocketClosedException closed) _lastCloseCode = closed.CloseCode;
            else if (ex?.InnerException is global::Discord.Net.WebSocketClosedException inner) _lastCloseCode = inner.CloseCode;
            if (_lastCloseCode == CloseDisallowedIntents)
                DiscordBridge.Once("intent-4014", "Discord: Discord refused the bot's Message Content intent (4014). Turn on Message Content Intent "
                                                + "under Bot in the Discord Developer Portal, then restart - text commands and chat need it.");
            return Task.CompletedTask;
        }

        internal static bool MessageContentMissing(ApplicationFlags? flags)
            => flags.HasValue && (flags.Value & (ApplicationFlags.GatewayMessageContent | ApplicationFlags.GatewayMessageContentLimited)) == 0;

        internal static IEnumerable<(string Field, string Value)> ChannelFields(DiscordConfig c)
        {
            yield return ("Channels.Chat", c.Channels?.Chat);
            yield return ("Channels.Announcements", c.Channels?.Announcements);
            yield return ("Channels.Leaderboard", c.Channels?.Leaderboard);
            yield return ("Channels.Marketplace", c.Channels?.Marketplace);
            yield return ("Channels.SiteEvents", c.Channels?.SiteEvents);
            yield return ("Channels.Admin", c.Channels?.Admin);
            yield return ("Channels.Commands", c.Channels?.Commands);
            yield return ("KmhChat.Channel", c.KmhChat?.Channel);
            yield return ("WorldChat.Channel", c.WorldChat?.Channel);
        }

        internal static IEnumerable<(string Field, string Value)> RoleFields(DiscordConfig c)
        {
            foreach (string s in c.Roles?.Moderators ?? Array.Empty<string>()) yield return ("Roles.Moderators", s);
            foreach (string s in c.Roles?.ConsoleAccess ?? Array.Empty<string>()) yield return ("Roles.ConsoleAccess", s);
        }

        // Resolvers are passed in so the same rules run against a test double; live callers use the gateway cache.
        internal static List<DoctorFinding> Inspect(DiscordConfig c, bool connected, string state, ApplicationFlags? flags, int closeCode,
                                                    Func<ulong, bool> guildJoined, Func<ulong, ulong> channelGuild, Func<ulong, ulong, bool> roleExists,
                                                    bool starting = false)
        {
            var found = new List<DoctorFinding>();
            void Add(DoctorLevel l, string text, string fix = "") => found.Add(new DoctorFinding(l, text, fix));
            const string File = "Config/Discord/DiscordConfig.json";

            if (c == null || !c.Enabled) return found;
            if (!connected && starting && closeCode == 0)
            {
                Add(DoctorLevel.Info, $"Discord: the bot is still connecting ({state}).", "Run 'kmh doctor' again in a minute.");
                return found;
            }
            if (c.CoordinatorMode)
            {
                if (!connected)
                    Add(DoctorLevel.Problem, "Discord: this server is not connected to its Discord coordinator (" + state + ").",
                        "Check Coordinator.Url in " + File + " and that the coordinator is running.");
                return found;
            }
            if (!c.IsEnabled)
            {
                Add(DoctorLevel.Warning, "Discord is on, but there is no bot token, so no bot connects.",
                    $"Set Bot.Token in {File} or the {DiscordTokenSource.EnvVar} environment variable, then restart.");
                return found;
            }
            if (closeCode == CloseDisallowedIntents || MessageContentMissing(flags))
                Add(DoctorLevel.Problem, "Discord: the Message Content intent is off for this bot, so text commands and the chat bridges receive empty messages"
                                       + (closeCode == CloseDisallowedIntents ? " and Discord refuses the connection." : "."),
                    "Discord Developer Portal -> your application -> Bot -> turn on Message Content Intent, then restart.");
            if (!connected)
            {
                Add(DoctorLevel.Problem, $"Discord: the bot is not connected (state: {state})."
                                       + (closeCode == CloseAuthenticationFailed ? " Discord rejected the token." : ""),
                    closeCode == CloseAuthenticationFailed
                        ? "Reset the bot token in the Developer Portal and paste the new one, then restart."
                        : "The log shows why; 'kmh reload discord' tries again.");
                return found;
            }

            ulong guild = DiscordConfig.ParseId(c.Bot?.GuildId);
            if (guild == 0)
                Add(DoctorLevel.Warning, "Discord: Bot.GuildId is not set, so commands are answered in any Discord the bot is in and role ids cannot be checked.",
                    $"Set Bot.GuildId in {File} to your Discord server id.");
            else if (!guildJoined(guild))
                Add(DoctorLevel.Problem, $"Discord: the bot is not in the Discord server Bot.GuildId names ({guild}).",
                    "Invite the bot with the 'bot' and 'applications.commands' scopes, or fix Bot.GuildId.");

            foreach ((string field, string value) in ChannelFields(c))
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                ulong id = DiscordConfig.ParseId(value);
                ulong where = id == 0 ? 0 : channelGuild(id);
                if (id == 0)
                    Add(DoctorLevel.Problem, $"Discord: {field} is '{value.Trim()}', which is not a channel id.", "Copy the channel's id (Developer Mode, right-click the channel).");
                else if (where == 0)
                    Add(DoctorLevel.Problem, $"Discord: {field} ({id}) is not a text channel the bot can see.",
                        "Check the id, and give the bot View Channel and Send Messages there.");
                else if (guild != 0 && where != guild && where != ulong.MaxValue)
                    Add(DoctorLevel.Warning, $"Discord: {field} ({id}) is in a different Discord server than Bot.GuildId.",
                        "Use a channel from your own Discord server.");
            }

            foreach ((string field, string value) in RoleFields(c))
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                ulong id = DiscordConfig.ParseId(value);
                if (id == 0)
                    Add(DoctorLevel.Warning, $"Discord: {field} has '{value.Trim()}', a role name; only role ids count, so it grants nothing.",
                        "Copy the role's id (Developer Mode, right-click the role).");
                else if (guild != 0 && !roleExists(guild, id))
                    Add(DoctorLevel.Problem, $"Discord: {field} has role id {id}, which is not a role in your Discord server.", "Fix or remove the id.");
            }

            if (c.TrustGuildAdministratorsOn)
                Add(DoctorLevel.Info, "Discord: everyone with Administrator in your Discord counts as a moderator (Roles.TrustGuildAdministrators).",
                    "Set it to false to rely on Roles.Moderators only.");
            else
                Add(DoctorLevel.Info, "Discord: Administrators in your Discord are not moderators here; only the Roles.Moderators role ids are "
                                    + "(Roles.TrustGuildAdministrators is false).",
                    "Set Roles.TrustGuildAdministrators to true only if every Discord Administrator should be a moderator.");
            return found;
        }

        public static List<DoctorFinding> Collect()
        {
            DiscordConfig c = DiscordBridge.Config;
            if (c == null) return new List<DoctorFinding>();
            DiscordSocketClient client = DiscordBridge.Client;
            bool connected = c.CoordinatorMode ? DiscordCoordinatorLink.Active : client?.ConnectionState == ConnectionState.Connected;
            string state = c.CoordinatorMode ? DiscordCoordinatorLink.Describe() : client == null ? "not started" : client.ConnectionState.ToString();
            return Inspect(c, connected, state, _flags, _lastCloseCode,
                g => client?.GetGuild(g) != null,
                ch => client?.GetChannel(ch) is SocketTextChannel t ? t.Guild?.Id ?? ulong.MaxValue
                    : client?.GetChannel(ch) is IMessageChannel ? ulong.MaxValue : 0,
                (g, r) => client?.GetGuild(g)?.GetRole(r) != null, Starting);
        }

        // What 'kmh setup' shows: whether the bot is really there, not whether a token is written down.
        public static string LiveState(out bool connected)
        {
            DiscordConfig c = DiscordBridge.Config;
            connected = DiscordBridge.Ready;
            if (c == null || !c.Enabled) return "off";
            if (!c.IsEnabled) return "enabled but no bot token - set KMH_DISCORD_BOT_TOKEN or Bot.Token";
            if (connected) return c.CoordinatorMode ? "connected through the coordinator" : DiscordBridge.DescribeStatus();
            return _lastCloseCode == CloseDisallowedIntents ? "not connected - Discord refused the Message Content intent"
                 : _lastCloseCode == CloseAuthenticationFailed ? "not connected - Discord rejected the bot token"
                 : "not connected - " + DiscordBridge.DescribeStatus();
        }

        public static void TestCommand(string[] args, Action<string> reply)
        {
            string sub = args != null && args.Length > 1 ? args[1].ToLowerInvariant() : "";
            if (sub != "test") { reply("Usage: kmh discord test"); return; }
            DiscordConfig c = DiscordBridge.Config;
            if (c == null || !c.IsEnabled) { reply("Discord is not set up: " + DiscordBridge.DescribeStatus()); return; }
            ulong channel = c.AdminChannelId;
            if (channel == 0) { reply("Set Channels.Admin in Config/Discord/DiscordConfig.json first - the test line goes there."); return; }
            string text = $"Colony Nexus test from {KmhServerIdentity.Name}: the bot can post here ({DateTime.UtcNow:u}).";
            if (c.CoordinatorMode)
            {
                if (!DiscordCoordinatorLink.Active) { reply("Not connected to the Discord coordinator, so nothing was sent."); return; }
                DiscordBridge.PostToChannel(channel, text);
                reply("Handed to the coordinator for the Admin channel. It cannot confirm delivery - check the channel.");
                return;
            }
            // Answered when Discord answers, so the command never holds the thread that ran it.
            reply("Posting a test line to the Admin channel; the result follows.");
            Task.Run(async () =>
            {
                Task<string> post = PostAsync(channel, text);
                string result = await Task.WhenAny(post, Task.Delay(TimeSpan.FromSeconds(15))).ConfigureAwait(false) == post
                    ? await post.ConfigureAwait(false) : "no answer from Discord within 15 seconds";
                try { reply(result == null ? $"Posted a test line to the Admin channel ({channel})." : "The test line was NOT posted: " + result); }
                catch (Exception ex) { ServerLog.Verbose($"Discord: the test result could not be shown ({ex.GetType().Name})."); }
            });
        }

        private static async Task<string> PostAsync(ulong channel, string text)
        {
            DiscordSocketClient client = DiscordBridge.Client;
            if (client == null || client.ConnectionState != ConnectionState.Connected) return "the bot is not connected (" + DiscordBridge.DescribeStatus() + ")";
            if (!(client.GetChannel(channel) is IMessageChannel ch)) return $"channel {channel} is not a text channel the bot can see";
            try
            {
                IUserMessage sent = await ch.SendMessageAsync(DiscordBridge.Redact(text), allowedMentions: AllowedMentions.None).ConfigureAwait(false);
                return sent == null ? "Discord returned no message" : null;
            }
            catch (Exception ex) { return Util.KmhSafe.Cap(ex.Message.Replace('\n', ' '), 200); }
        }
    }
}
