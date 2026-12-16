using System;
using System.Collections.Generic;
using System.Linq;
using KMHServerAddon.Features.Guilds;
using KMHServerAddon.Features.Moderation;
using KMHServerAddon.Features.Treasury;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Maintenance
{
    // Each check drives the exploit as a player would send it.
    internal static class KmhSecurityAuditSelfTest
    {
        public static List<(string, bool, string)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe)
            {
                try { (bool ok, string detail) = probe(); r.Add((name, ok, detail)); }
                catch (Exception ex) { r.Add((name, false, $"threw: {ex.Message}")); }
                finally { JsonFileStore.ClearFailureStateForTest(); }
            }
            string Fresh(string tag) => "selftest_" + tag + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);

            GuildNameCollision(Check, Fresh);
            PaddedOwnerName(Check);
            QuestSubmitKinds(Check, Fresh);
            TxnNamespace(Check, Fresh);
            DonationRollback(Check, Fresh);
            WithdrawalCrashWindows(Check, Fresh);
            ApiHelloProof(Check);
            ConsoleAndDiscordGates(Check);
            SharedDiscordChannel(Check);
            OfficialRelayChannel(Check);
            BotCommands(Check);
            GuildRankLimits(Check, Fresh);
            ItemDepositClaims(Check, Fresh);
            ValueLeaks(Check, Fresh);
            WantCrashWindows(Check, Fresh);
            EscrowCrashWindows(Check, Fresh);
            BootOrder(Check);
            TransportLimits(Check, Fresh);
            GuildNameReuse(Check, Fresh);
            LegacyStaleAlliance(Check, Fresh);
            AllianceConsent(Check, Fresh);
            GuildChatIngress(Check, Fresh);
            QuestClaimLocks(Check, Fresh);
            EnforcementSwitchOn(Check, Fresh);
            WashTradeBoost(Check, Fresh);
            GearListingVeto(Check, Fresh);
            WebpFrameBomb(Check);
            CatalogIntake(Check, Fresh);
            DurableStores(Check);
            GearBlobBinding(Check, Fresh);
            WorldDeliveryDurability(Check, Fresh);
            LedgerGrowth(Check, Fresh);
            PersistedBounds(Check, Fresh);
            SaveTickets(Check);
            EconomyContainment(Check, Fresh);
            GuildOnlyBoards(Check, Fresh);
            Check("Connected withdrawal: Global saying the hold was released ends the operation rather than retrying it", () =>
            {
                var closed = new Features.Global.GlobalCallResult { Status = 409, ErrorCode = "KMH-TRS-972" };
                bool personal = Features.Global.Treasury.ConnectedTreasuryService.ProvesNothingLanded(closed, guild: false);
                bool guild = Features.Global.Treasury.ConnectedTreasuryService.ProvesNothingLanded(closed, guild: true);
                // Anything that does not prove it keeps retrying: an unknown code, an outage, a rate limit.
                bool unproven = !Features.Global.Treasury.ConnectedTreasuryService.ProvesNothingLanded(new Features.Global.GlobalCallResult { Status = 409, ErrorCode = "KMH-TRS-000" }, false)
                             && !Features.Global.Treasury.ConnectedTreasuryService.ProvesNothingLanded(new Features.Global.GlobalCallResult { Status = 503, ErrorCode = "KMH-TRS-972" }, false)
                             && !Features.Global.Treasury.ConnectedTreasuryService.ProvesNothingLanded(new Features.Global.GlobalCallResult { Status = 429, ErrorCode = "KMH-TRS-972" }, false);
                return (personal && guild && unproven, $"personal={personal} guild={guild} othersRetry={unproven}");
            });
            return r;
        }

        // An admitted player: every real login is held for sign-in first, and these checks start after that.
        private static ServerClient Client(string user)
        {
            var c = new ServerClient(null, null, createListener: false);
            c.GetData<UserFile>(new UserFile { Username = user });
            Features.Enforcement.EnforcementAdmission.AdmitUnheldForTest(c);
            return c;
        }

        // A tokenless hello matched by address would let anyone behind the same NAT, VPN or tunnel act as that player.
        // Read from source, because the offline runner has no RWT session to drive a real hello against.
        private static void ApiHelloProof(Action<string, Func<(bool, string)>> Check)
        {
            Check("API transport: a hello is admitted on its token alone, never on a name and an address", () =>
            {
                string src = ReadSource(System.IO.Path.Combine("Features", "Transport", "KmhApiServer.cs"));
                if (src == null) return (false, "source not found beside the build - cannot check");
                int start = src.IndexOf("if (_requireAuth)", StringComparison.Ordinal);
                int end = start < 0 ? -1 : src.IndexOf("unauth mode", start, StringComparison.Ordinal);
                if (start < 0 || end < 0) return (false, "auth branch not found");
                string branch = src.Substring(start, end - start);
                bool tokenOnly = branch.Contains("TryConsumeToken(token, out user, out owner)")
                              && !branch.Contains("ResolveClient(") && !branch.Contains("RemoteEndPoint")
                              && !branch.Contains("else if (");
                bool noFallback = !src.Contains("TryAuthBySession") && !src.Contains("IpMatches(");
                return (tokenOnly && noFallback, $"tokenOnly={tokenOnly} fallbackGone={noFallback}");
            });
        }

        // Tier-4 reach by account name, Discord role name or foreign Discord server; owner-link code sent to Admin.
        private static void ConsoleAndDiscordGates(Action<string, Func<(bool, string)>> Check)
        {
            Check("kmh global: an admin account called \"console\" is refused; the real console still runs it", () =>
            {
                var said = new List<string>();
                AdminCommands.KmhServerCommands.Dispatch(new[] { "global", "unlink", "confirm" }, true, "console", said.Add);
                bool refused = said.Exists(s => s.Contains("only be run from the server console"));
                var console = new List<string>();
                AdminCommands.KmhServerCommands.Dispatch(new[] { "global", "nosuch" }, true, "someone", console.Add, fromConsole: true);
                bool runs = console.Contains(AdminCommands.KmhGlobalCommands.UsageForTest);
                return (refused && runs, $"refused={refused} consoleRuns={runs}");
            });

            Check("Discord: a registered secret such as the owner-link code never reaches a Discord post", () =>
            {
                string code = "QZXW-" + Guid.NewGuid().ToString("N").Substring(0, 4).ToUpperInvariant();
                KmhRedact.RegisterSecret(code);
                string line = Features.Discord.DiscordBridge.Redact($"    1. Open https://global.example/link-server?code={code}");
                return (!line.Contains(code), line);
            });

            const ulong OurGuild = 111000000000000001, OtherGuild = 999000000000000009;
            const ulong AdminCh = 222000000000000002, OtherCh = 888000000000000008;
            const string ConsoleRole = "333000000000000003";
            Features.Discord.DiscordConfig Cfg(string guild)
            {
                var c = new Features.Discord.DiscordConfig();
                c.Bot.GuildId = guild;
                c.Channels.Admin = AdminCh.ToString();
                c.Roles.Moderators = new[] { "moderator" };
                c.Roles.ConsoleAccess = new[] { "owner", ConsoleRole };
                c.Roles.TrustGuildAdministrators = true;
                c.Console.Allow = true;
                return c;
            }
            Kmh.Discord.Wire.KmhDiscordCommandRequest Req(ulong guild, ulong channel, bool admin, string roleId, string roleName)
            {
                var q = new Kmh.Discord.Wire.KmhDiscordCommandRequest { GuildId = guild, ChannelId = channel, IsGuildAdministrator = admin, Path = "status" };
                if (roleId != null) q.RoleIds.Add(roleId);
                if (roleName != null) q.RoleNames.Add(roleName);
                return q;
            }
            Features.Discord.DiscordConfig WithModRole(Features.Discord.DiscordConfig c)
            {
                c.Roles.Moderators = new[] { "666000000000000006" };
                return c;
            }

            Check("Discord: Administrator of some other Discord server is no moderator here", () =>
            {
                var cfg = Cfg("");
                bool foreign = Features.Discord.DiscordSlashCommands.IsMod(Req(OtherGuild, OtherCh, true, null, null), cfg);
                bool ours = Features.Discord.DiscordSlashCommands.IsMod(Req(OurGuild, AdminCh, true, null, null), cfg);
                var pinned = Cfg(OurGuild.ToString());
                bool wrongGuild = Features.Discord.DiscordSlashCommands.FromAllowedGuild(Req(OtherGuild, AdminCh, true, null, null), pinned);
                bool rightGuild = Features.Discord.DiscordSlashCommands.FromAllowedGuild(Req(OurGuild, AdminCh, true, null, null), pinned);
                return (!foreign && ours && !wrongGuild && rightGuild,
                        $"foreignAdmin={foreign} ours={ours} wrongGuild={wrongGuild} rightGuild={rightGuild}");
            });

            // Trusting Administrator is the owner's switch; an unmigrated schema-1 file keeps it only on an install that ran an older build.
            Check("Discord: Administrator is a moderator only where Roles.TrustGuildAdministrators is on, or on an older install's unmigrated v1 config", () =>
            {
                var off = Cfg(OurGuild.ToString());
                off.Roles.TrustGuildAdministrators = false;
                bool modOff = Features.Discord.DiscordSlashCommands.IsMod(Req(OurGuild, AdminCh, true, null, null), off);
                bool trustOff = Features.Discord.DiscordSlashCommands.TrustsAdministrator(Req(OurGuild, AdminCh, true, null, null), off);
                var on = Cfg(OurGuild.ToString());
                bool modOn = Features.Discord.DiscordSlashCommands.IsMod(Req(OurGuild, AdminCh, true, null, null), on);
                var v1 = Cfg(OurGuild.ToString());
                v1.Roles.TrustGuildAdministrators = false;
                v1.SchemaVersion = 1;
                bool hadPredating = Features.Discord.DiscordConfig.PredatingInstall;
                Features.Discord.DiscordConfig.PredatingInstall = true;
                bool modV1Old = Features.Discord.DiscordSlashCommands.IsMod(Req(OurGuild, AdminCh, true, null, null), v1);
                Features.Discord.DiscordConfig.PredatingInstall = false;
                bool modV1New = Features.Discord.DiscordSlashCommands.IsMod(Req(OurGuild, AdminCh, true, null, null), v1);
                Features.Discord.DiscordConfig.PredatingInstall = hadPredating;
                bool modV1 = modV1Old && !modV1New;
                bool fresh = !new Features.Discord.DiscordConfig().TrustGuildAdministratorsOn;
                bool roleStill = Features.Discord.DiscordSlashCommands.IsMod(Req(OurGuild, AdminCh, false, "666000000000000006", null), WithModRole(off));
                bool wired = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordSlashCommands", "DoBan").Contains("TrustsAdministrator")
                          && !Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordSlashCommands", "RequireModeration").Contains("get_IsGuildAdministrator");
                bool ok = !modOff && !trustOff && modOn && modV1 && fresh && roleStill && wired;
                return (ok, $"off={modOff} on={modOn} v1File={modV1} newInstallTrusts={!fresh} moderatorRoleStillWorks={roleStill} banAndModerationAskTheSwitch={wired}");
            });

            Check("Discord: kmh doctor names a guild the bot is not in, ids that do not resolve, a refused intent, and a bot still starting only as info", () =>
            {
                var cfg = Cfg(OurGuild.ToString());
                cfg.Bot.Token = "selftest-token-not-real";
                cfg.Roles.Moderators = new[] { "777000000000000007", "moderator" };
                cfg.Channels.Marketplace = "999";
                List<AdminCommands.DoctorFinding> Doctor(bool connected, bool inGuild, int close, global::Discord.ApplicationFlags? flags, bool starting)
                    => Features.Discord.DiscordHealth.Inspect(cfg, connected, "Disconnected", flags, close,
                        g => inGuild, ch => ch == AdminCh ? OurGuild : 0, (g, r) => false, starting);
                bool Has(List<AdminCommands.DoctorFinding> f, AdminCommands.DoctorLevel l, string text)
                    => f.Exists(x => x.Level == l && x.Text.Contains(text));
                var live = Doctor(true, false, 0, global::Discord.ApplicationFlags.GatewayMessageContent, false);
                bool guild = Has(live, AdminCommands.DoctorLevel.Problem, "not in the Discord server");
                bool channel = Has(live, AdminCommands.DoctorLevel.Problem, "Channels.Marketplace") && !live.Exists(x => x.Text.Contains("Channels.Admin"));
                bool role = Has(live, AdminCommands.DoctorLevel.Problem, "777000000000000007") && Has(live, AdminCommands.DoctorLevel.Warning, "'moderator'");
                bool intent = Has(Doctor(false, true, Features.Discord.DiscordHealth.CloseDisallowedIntents, null, false), AdminCommands.DoctorLevel.Problem, "Message Content")
                           && Has(Doctor(true, true, 0, global::Discord.ApplicationFlags.GatewayPresence, false), AdminCommands.DoctorLevel.Problem, "Message Content");
                var starting = Doctor(false, true, 0, null, true);
                bool grace = starting.Count == 1 && starting[0].Level == AdminCommands.DoctorLevel.Info;
                bool down = Has(Doctor(false, true, 0, null, false), AdminCommands.DoctorLevel.Problem, "not connected");
                bool wired = Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.AdminCommands.KmhDoctor", "Collect").Contains("Collect")
                          && Maintenance.KmhIlReader.CallsMadeBy("KMHServerAddon.AdminCommands.KmhSetupCommands", "Steps").Contains("LiveState");
                bool ok = guild && channel && role && intent && grace && down && wired;
                return (ok, $"guild={guild} channel={channel} role={role} intent={intent} startingIsInfo={grace} downIsProblem={down} doctorAndSetupAsk={wired}");
            });

            Check("Discord: with Bot.GuildId set, a command from another Discord server is not served at all", () =>
            {
                var had = Features.Discord.DiscordBridge.Config;
                try
                {
                    Features.Discord.DiscordBridge.SetConfigForTest(Cfg(OurGuild.ToString()));
                    var res = Features.Discord.DiscordSlashCommands.ExecuteAsync(Req(OtherGuild, OtherCh, false, null, null)).GetAwaiter().GetResult();
                    return (res.IsError && (res.Content ?? "").Contains("does not serve"), $"error={res.IsError} '{res.Content}'");
                }
                finally { Features.Discord.DiscordBridge.SetConfigForTest(had); }
            });

            Check("Discord: console and moderator roles match by id only - a self-made role called \"owner\" gets nothing", () =>
            {
                var cfg = Cfg(OurGuild.ToString());
                bool byName = Features.Discord.DiscordSlashCommands.RequireConsole(Req(OurGuild, AdminCh, false, "444000000000000004", "Owner"), cfg) == null;
                bool byId = Features.Discord.DiscordSlashCommands.RequireConsole(Req(OurGuild, AdminCh, false, ConsoleRole, "whatever"), cfg) == null;
                bool modByName = Features.Discord.DiscordSlashCommands.IsMod(Req(OurGuild, AdminCh, false, "555000000000000005", "moderator"), cfg);
                var noAdminChannel = Cfg(OurGuild.ToString());
                noAdminChannel.Channels.Admin = "";
                bool anywhere = Features.Discord.DiscordSlashCommands.RequireConsole(Req(OurGuild, OtherCh, false, ConsoleRole, null), noAdminChannel) == null;
                bool wrongChannel = Features.Discord.DiscordSlashCommands.RequireConsole(Req(OurGuild, OtherCh, false, ConsoleRole, null), cfg) == null;
                List<string> named = Features.Discord.DiscordConfig.NamedRoleEntries(cfg.Roles);
                bool warned = named.Count == 2 && named.Contains("owner") && named.Contains("moderator");
                return (!byName && byId && !modByName && !anywhere && !wrongChannel && warned,
                        $"consoleByName={byName} consoleById={byId} modByName={modByName} noAdminChannel={anywhere} wrongChannel={wrongChannel} named={string.Join(",", named)}");
            });

            // An owner reading "no token" after switching the bridge off would believe the file holds no credential.
            Check("Discord: a bridge switched off with a token stored says it is off, not that there is no token", () =>
            {
                var had = Features.Discord.DiscordBridge.Config;
                try
                {
                    var off = Cfg(OurGuild.ToString());
                    off.Enabled = false;
                    off.Bot.Token = "fixture-not-a-token";
                    Features.Discord.DiscordBridge.SetConfigForTest(off);
                    string offSays = Features.Discord.DiscordBridge.DescribeStatus();
                    var empty = Cfg(OurGuild.ToString());
                    Features.Discord.DiscordBridge.SetConfigForTest(empty);
                    string emptySays = Features.Discord.DiscordBridge.DescribeStatus();
                    bool emptyOk = Features.Discord.DiscordTokenSource.FromEnvironment || emptySays.Contains("no Bot.Token");
                    bool ok = offSays.Contains("Enabled is false") && !offSays.Contains("no Bot.Token") && emptyOk;
                    return (ok, $"off: '{offSays}'; on without a token: '{emptySays}'");
                }
                finally { Features.Discord.DiscordBridge.SetConfigForTest(had); }
            });
        }

        // On a shared Discord channel, world chat must leave pictures and Global-off text to KMH chat.
        private static void SharedDiscordChannel(Action<string, Func<(bool, string)>> Check)
        {
            Check("Discord: on a shared channel, world chat takes only what it will carry; the rest stays with KMH chat", () =>
            {
                var cfg = new Features.Discord.DiscordConfig();
                cfg.Channels.Chat = cfg.KmhChat.Channel = cfg.WorldChat.Channel = "777000000000000007";
                ulong ch = 777000000000000007;
                bool picture = Features.Discord.DiscordBridge.WorldCarries(cfg, ch, hasText: false, fromBot: false, relayUp: true);
                bool offline = Features.Discord.DiscordBridge.WorldCarries(cfg, ch, hasText: true, fromBot: false, relayUp: false);
                bool bot = Features.Discord.DiscordBridge.WorldCarries(cfg, ch, hasText: true, fromBot: true, relayUp: true);
                bool text = Features.Discord.DiscordBridge.WorldCarries(cfg, ch, hasText: true, fromBot: false, relayUp: true);
                return (!picture && !offline && !bot && text, $"picture={picture} globalOff={offline} bot={bot} text={text}");
            });
        }

        private static void OfficialRelayChannel(Action<string, Func<(bool, string)>> Check)
        {
            Check("Discord: the official Global Chat channel is Global's: a server posts its chat there but takes nothing from it, and runs no world chat or in-game relay there", () =>
            {
                ulong official = Features.Discord.KmhOfficialRelay.ChannelId, other = 777000000000000007;
                var cfg = new Features.Discord.DiscordConfig();
                cfg.Channels.Chat = cfg.KmhChat.Channel = cfg.WorldChat.Channel = official.ToString();
                cfg.WorldChat.RelayInGame = true;
                bool worldOff = cfg.WorldChatChannelId == 0 && !cfg.WorldChatRelayInGameOn
                                && !Features.Discord.DiscordBridge.WorldCarries(cfg, official, hasText: true, fromBot: false, relayUp: true);
                bool postsStill = cfg.KmhChatChannelId == official && cfg.ChatBridgeChannelId == official;
                bool takesNothing = !Features.Discord.DiscordBridge.RelaysInbound(official) && Features.Discord.DiscordBridge.RelaysInbound(other);
                var elsewhere = new Features.Discord.DiscordConfig();
                elsewhere.WorldChat.Channel = other.ToString();
                elsewhere.WorldChat.RelayInGame = true;
                bool othersKept = elsewhere.WorldChatChannelId == other && elsewhere.WorldChatRelayInGameOn;
                var chatThere = new Features.Discord.DiscordConfig();
                chatThere.WorldChat.Channel = other.ToString();
                chatThere.WorldChat.RelayInGame = true;
                chatThere.KmhChat.Channel = official.ToString();
                var rwtThere = new Features.Discord.DiscordConfig();
                rwtThere.WorldChat.Channel = other.ToString();
                rwtThere.WorldChat.RelayInGame = true;
                rwtThere.Channels.Chat = official.ToString();
                worldOff = worldOff && !chatThere.WorldChatRelayInGameOn && !rwtThere.WorldChatRelayInGameOn;
                othersKept = othersKept && Features.Discord.KmhWorldChatDiscordBridge.RelaysInGame(elsewhere, signedIntoGlobal: false)
                             && !Features.Discord.KmhWorldChatDiscordBridge.RelaysInGame(elsewhere, signedIntoGlobal: true);
                List<string> calls = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Discord.DiscordBridge", "HandleMessageAsync");
                bool wired = calls.Contains("RelaysInbound");
                return (worldOff && postsStill && takesNothing && othersKept && wired,
                        $"world chat and in-game relay off there={worldOff}; own chat still posts there={postsStill}; nothing taken from it={takesNothing}; "
                      + $"another channel keeps world chat and the in-game relay={othersKept}; the message handler asks={wired}");
            });

            Check("Discord: a person's line in the official Global Chat channel reaches neither chat bridge, while the same line in a server's own channels does", () =>
            {
                const ulong Guild = 111000000000000001, OwnKmh = 777000000000000008, OwnRwt = 777000000000000009;
                ulong official = Features.Discord.KmhOfficialRelay.ChannelId;
                var had = Features.Discord.DiscordBridge.Config;
                var hadChannels = Features.Discord.DiscordCoordinatorLink.Channels;
                ulong id = 9000;
                Features.Discord.KmhDiscordMessage Person(string text, ulong ch) => new Features.Discord.KmhDiscordMessage
                {
                    Id = ++id, Content = text, GuildId = Guild,
                    Author = new Features.Discord.KmhDiscordUser { Id = 666000000000000016, Username = "someone", Display = "someone" },
                    Channel = new Features.Discord.KmhDiscordChannel(ch, false, (c, t, comp) => System.Threading.Tasks.Task.CompletedTask),
                };
                bool Relayed(string token)
                    => Features.Chat.ChatStore.Recent(Features.Chat.ChatChannels.Server).Exists(m => m.Origin == "discord" && (m.Body ?? "").Contains(token));
                Features.Discord.DiscordConfig Cfg(ulong rwt, ulong kmh)
                {
                    var c = new Features.Discord.DiscordConfig { Enabled = true };
                    c.Bot.Token = "fixture-not-a-token"; c.Bot.GuildId = Guild.ToString(); c.Bot.RequireMention = false;
                    c.Channels.Chat = rwt == 0 ? "" : rwt.ToString();
                    c.KmhChat.Channel = kmh.ToString();
                    return c;
                }
                try
                {
                    Features.Discord.DiscordCoordinatorLink.SetChannelsForTest(new Dictionary<string, ulong>());
                    string onOfficial = "officialline" + Guid.NewGuid().ToString("N").Substring(0, 8), onOwn = "ownline" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    int asked0 = Features.Discord.DiscordChatBridge.AskedForTest;
                    Features.Discord.DiscordBridge.SetConfigForTest(Cfg(official, official));
                    Features.Discord.DiscordBridge.HandleMessageForTest(Person(onOfficial, official)).Wait();
                    int askedOfficial = Features.Discord.DiscordChatBridge.AskedForTest - asked0;
                    Features.Discord.DiscordBridge.SetConfigForTest(Cfg(0, OwnKmh));
                    Features.Discord.DiscordBridge.HandleMessageForTest(Person(onOwn, OwnKmh)).Wait();
                    Features.Discord.DiscordBridge.SetConfigForTest(Cfg(OwnRwt, OwnKmh));
                    int asked1 = Features.Discord.DiscordChatBridge.AskedForTest;
                    Features.Discord.DiscordBridge.HandleMessageForTest(Person("rwtline", OwnRwt)).Wait();
                    int askedOwn = Features.Discord.DiscordChatBridge.AskedForTest - asked1;
                    bool officialKept = !Relayed(onOfficial) && askedOfficial == 0, ownKept = Relayed(onOwn) && askedOwn == 1;
                    return (officialKept && ownKept, $"official channel: server chat {Relayed(onOfficial)}, RWT chat asked {askedOfficial} (want false/0); "
                                                   + $"own channels: server chat {Relayed(onOwn)}, RWT chat asked {askedOwn} (want true/1)");
                }
                finally
                {
                    Features.Discord.DiscordBridge.SetConfigForTest(had);
                    Features.Discord.DiscordCoordinatorLink.SetChannelsForTest(hadChannels);
                }
            });
        }

        // With bot relaying on, a bot or webhook is still only chat: on the local gateway and through the coordinator.
        private static void BotCommands(Action<string, Func<(bool, string)>> Check)
        {
            const ulong Guild = 111000000000000001, CommandCh = 222000000000000002, ChatCh = 777000000000000007;
            var had = Features.Discord.DiscordBridge.Config;
            var hadChannels = Features.Discord.DiscordCoordinatorLink.Channels;
            var cfg = new Features.Discord.DiscordConfig { Enabled = true };
            cfg.Bot.Token = "fixture-not-a-token";
            cfg.Bot.GuildId = Guild.ToString();
            cfg.Bot.RequireMention = false;
            cfg.Channels.Admin = CommandCh.ToString();
            cfg.KmhChat.Channel = ChatCh.ToString();
            cfg.KmhChat.RelayBots = cfg.WorldChat.RelayBots = true;
            var replies = new List<string>();
            ulong id = 5000;
            Features.Discord.KmhDiscordMessage Direct(string text, ulong ch, bool bot, bool hook) => new Features.Discord.KmhDiscordMessage
            {
                Id = ++id, Content = text, GuildId = Guild,
                Author = new Features.Discord.KmhDiscordUser { Id = 666000000000000006, Username = "relay", Display = "relay", IsBot = bot, IsWebhook = hook },
                Channel = new Features.Discord.KmhDiscordChannel(ch, false, (c, t, comp) => { lock (replies) replies.Add(t); return System.Threading.Tasks.Task.CompletedTask; }),
            };
            Kmh.Discord.Wire.KmhDiscordInbound Wire(string text, ulong ch, bool bot, bool hook) => new Kmh.Discord.Wire.KmhDiscordInbound
            {
                Kind = Kmh.Discord.Wire.KmhDiscordInboundKind.Message, MessageId = ++id, ChannelId = ch, GuildId = Guild, Content = text,
                AuthorId = 666000000000000006, AuthorName = "relay", AuthorDisplay = "relay", AuthorIsBot = bot, AuthorIsWebhook = hook,
            };
            // Commands run one at a time on their own queue, so a marker behind them says they are done.
            void Drain()
            {
                var done = new System.Threading.Tasks.TaskCompletionSource<bool>();
                Features.Discord.DiscordBridge.QueueForTest(() => { done.TrySetResult(true); return System.Threading.Tasks.Task.CompletedTask; });
                done.Task.Wait(10000);
            }
            int Answers(Action send)
            {
                lock (replies) replies.Clear();
                Features.Discord.DiscordCoordinatorLink.ClearOutboxForTest();
                send();
                Drain();
                lock (replies) return replies.Count + Features.Discord.DiscordCoordinatorLink.OutboxCountForTest;
            }
            bool Relayed(string token)
                => Features.Chat.ChatStore.Recent(Features.Chat.ChatChannels.Server).Exists(m => m.Origin == "discord" && (m.Body ?? "").Contains(token));

            Check("Discord: with bot relaying on, a bot or webhook is never obeyed as a command, directly or through the coordinator", () =>
            {
                try
                {
                    Features.Discord.DiscordBridge.SetConfigForTest(cfg);
                    Features.Discord.DiscordCoordinatorLink.SetChannelsForTest(new Dictionary<string, ulong>());
                    int bot = Answers(() => Features.Discord.DiscordBridge.HandleMessageForTest(Direct("!kmh-help", CommandCh, true, false)).Wait());
                    int hook = Answers(() => Features.Discord.DiscordBridge.HandleMessageForTest(Direct("!kmh-help", CommandCh, false, true)).Wait());
                    int viaBot = Answers(() => Features.Discord.DiscordBridge.OnCoordinatorEvent(Wire("!kmh-help", CommandCh, true, false)).Wait());
                    int viaHook = Answers(() => Features.Discord.DiscordBridge.OnCoordinatorEvent(Wire("!kmh-help", CommandCh, false, true)).Wait());
                    int person = Answers(() => Features.Discord.DiscordBridge.HandleMessageForTest(Direct("!kmh-help", CommandCh, false, false)).Wait());
                    int viaPerson = Answers(() => Features.Discord.DiscordBridge.OnCoordinatorEvent(Wire("!kmh-help", CommandCh, false, false)).Wait());
                    return (bot == 0 && hook == 0 && viaBot == 0 && viaHook == 0 && person == 1 && viaPerson == 1,
                            $"bot={bot} webhook={hook} coordinator bot={viaBot} coordinator webhook={viaHook} (all want 0); person={person} coordinator person={viaPerson} (want 1)");
                }
                finally
                {
                    Features.Discord.DiscordBridge.SetConfigForTest(had);
                    Features.Discord.DiscordCoordinatorLink.SetChannelsForTest(hadChannels);
                    Features.Discord.DiscordCoordinatorLink.ClearOutboxForTest();
                }
            });

            Check("Discord: where commands need a mention, a link code this server issued is taken in its chat channel without one, and nothing else is", () =>
            {
                const string User = "selftest_linkcode";
                var mention = new Features.Discord.DiscordConfig { Enabled = true };
                mention.Bot.Token = "fixture-not-a-token";
                mention.Bot.GuildId = Guild.ToString();
                mention.Bot.RequireMention = true;
                mention.Channels.Chat = ChatCh.ToString();
                mention.KmhChat.Channel = ChatCh.ToString();
                try
                {
                    Features.Discord.DiscordBridge.SetConfigForTest(mention);
                    Features.Discord.DiscordCoordinatorLink.SetChannelsForTest(new Dictionary<string, ulong>());
                    string code = Features.Discord.DiscordLinkFlow.IssueCodeFor(User);
                    int other = Answers(() => Features.Discord.DiscordBridge.HandleMessageForTest(Direct("!kmh-link ZZZZZZ", ChatCh, false, false)).Wait());
                    int help = Answers(() => Features.Discord.DiscordBridge.HandleMessageForTest(Direct("!kmh-help", ChatCh, false, false)).Wait());
                    int own = Answers(() => Features.Discord.DiscordBridge.HandleMessageForTest(Direct("!kmh-link " + code, ChatCh, false, false)).Wait());
                    bool waiting = Features.Discord.DiscordLinkFlow.TryTakeConfirmation(User, out _, out _);
                    bool leaked = Relayed(code);
                    return (other == 0 && help == 0 && own == 1 && waiting && !leaked,
                            $"another server's code={other} help={help} (want 0); own code={own} (want 1), awaiting confirmation={waiting}, relayed as chat={leaked}");
                }
                finally
                {
                    Features.Discord.DiscordBridge.SetConfigForTest(had);
                    Features.Discord.DiscordCoordinatorLink.SetChannelsForTest(hadChannels);
                    Features.Discord.DiscordCoordinatorLink.ClearOutboxForTest();
                    Features.Discord.DiscordLinkFlow.TryTakeConfirmation(User, out _, out _);
                }
            });

            Check("Discord: with bot relaying on, a bot's and a webhook's ordinary chat is still relayed on both paths", () =>
            {
                try
                {
                    Features.Discord.DiscordBridge.SetConfigForTest(cfg);
                    Features.Discord.DiscordCoordinatorLink.SetChannelsForTest(new Dictionary<string, ulong>());
                    string a = "botline-" + Guid.NewGuid().ToString("N").Substring(0, 8), b = "hookline-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    Features.Discord.DiscordBridge.HandleMessageForTest(Direct("status " + a, ChatCh, true, false)).Wait();
                    Features.Discord.DiscordBridge.OnCoordinatorEvent(Wire("status " + b, ChatCh, false, true)).Wait();
                    bool direct = Relayed(a), coordinator = Relayed(b);
                    return (direct && coordinator, $"direct bot relayed={direct} coordinator webhook relayed={coordinator}");
                }
                finally
                {
                    Features.Discord.DiscordBridge.SetConfigForTest(had);
                    Features.Discord.DiscordCoordinatorLink.SetChannelsForTest(hadChannels);
                    Features.Discord.DiscordCoordinatorLink.ClearOutboxForTest();
                }
            });
        }

        // An admin must not lift the admin withdraw cap, nor any member cancel or demolish a guild site.
        private static void GuildRankLimits(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            (string guild, string owner, string admin, string officer, string member) Seed()
            {
                string g = "Rank " + Guid.NewGuid().ToString("N").Substring(0, 8);
                string o = Fresh("gown"), a = Fresh("gadm"), f = Fresh("goff"), m = Fresh("gmem");
                if (!GuildStore.CreateGuildAndJoinAsAdmin(o, g, out string why)) throw new Exception("seed: " + why);
                GuildStore.SetOpenJoin(o, true, out _);
                foreach (string u in new[] { a, f, m })
                    if (!GuildStore.JoinGuild(u, g, out why)) throw new Exception("join: " + why);
                GuildStore.Promote(o, f);
                for (int i = 0; i < 3; i++) GuildStore.Promote(o, a);
                if (GuildStore.RankOf(a) != Features.Guilds.Dto.GuildMemberDto.RankAdmin
                 || GuildStore.RankOf(f) != Features.Guilds.Dto.GuildMemberDto.RankOfficer)
                    throw new Exception($"ranks: admin={GuildStore.RankOf(a)} officer={GuildStore.RankOf(f)}");
                return (g, o, a, f, m);
            }
            void Drop((string guild, string owner, string admin, string officer, string member) s)
            {
                foreach (string u in new[] { s.member, s.officer, s.admin, s.owner }) GuildStore.Leave(u, out _);
            }
            int AdminCap(string who) => GuildStore.BuildEnvelopeFor(who).Guild?.Settings?.AdminDailyWithdrawCap ?? int.MinValue;

            Check("Guild settings: an admin cannot lift the admin withdraw cap; the owner can set it", () =>
            {
                var s = Seed();
                try
                {
                    var capped = new Features.Guilds.Dto.GuildSettingsDto { AdminDailyWithdrawCap = 1000 };
                    bool ownerSet = GuildStore.SaveSettings(s.owner, capped) && AdminCap(s.owner) == 1000;
                    var lifted = new Features.Guilds.Dto.GuildSettingsDto { AdminDailyWithdrawCap = -1, MemberDailyWithdrawCap = 50 };
                    GuildStore.SaveSettings(s.admin, lifted);
                    bool held = AdminCap(s.owner) == 1000;
                    bool otherFieldsSaved = GuildStore.BuildEnvelopeFor(s.owner).Guild?.Settings?.MemberDailyWithdrawCap == 50;
                    bool ownerAgain = GuildStore.SaveSettings(s.owner, new Features.Guilds.Dto.GuildSettingsDto { AdminDailyWithdrawCap = 500 })
                                   && AdminCap(s.owner) == 500;
                    // Nor via a lower rank: an unlimited member cap hands the admin's alt what the admin cap withholds.
                    int MemberCap() => GuildStore.BuildEnvelopeFor(s.owner).Guild?.Settings?.MemberDailyWithdrawCap ?? int.MinValue;
                    bool unlimitedRefused = !GuildStore.SaveSettings(s.admin, new Features.Guilds.Dto.GuildSettingsDto { MemberDailyWithdrawCap = -1 }, out _);
                    bool overRefused = !GuildStore.SaveSettings(s.admin, new Features.Guilds.Dto.GuildSettingsDto { ModeratorDailyWithdrawCap = 501 }, out _);
                    bool underSaved = GuildStore.SaveSettings(s.admin, new Features.Guilds.Dto.GuildSettingsDto { MemberDailyWithdrawCap = 400 }) && MemberCap() == 400;
                    bool ownerLifts = GuildStore.SaveSettings(s.owner, new Features.Guilds.Dto.GuildSettingsDto { AdminDailyWithdrawCap = 500, MemberDailyWithdrawCap = -1 })
                                   && MemberCap() == -1;
                    bool lowerRanks = unlimitedRefused && overRefused && underSaved && ownerLifts;
                    return (ownerSet && held && otherFieldsSaved && ownerAgain && lowerRanks,
                            $"ownerSet={ownerSet} capAfterAdmin={AdminCap(s.owner)} memberCapSaved={otherFieldsSaved} ownerAgain={ownerAgain} "
                          + $"lowerRank unlimitedRefused={unlimitedRefused} overRefused={overRefused} underSaved={underSaved} ownerLifts={ownerLifts}");
                }
                finally { Drop(s); }
            });

            Check("Guild sites: a plain member cannot cancel or demolish one; an officer can, but never over stored goods", () =>
            {
                var s = Seed();
                int tile = 7_000_000 + new Random().Next(0, 900_000);
                int mine = tile + 1;
                try
                {
                    Features.Sites.SiteStore.InsertSiteForTest(tile, "", 4);
                    Features.Sites.Dto.SiteEntry site = Features.Sites.SiteStore.SiteForTest(tile);
                    site.OwnerKind = Features.Sites.Dto.SiteEntry.OwnerGuildKind;
                    site.ControllingGuild = s.guild;
                    Features.Sites.SiteStore.BindGuildForTest(tile, Features.Guilds.GuildIdentity.Of(s.guild));
                    site.Buildings = new List<Features.Sites.Dto.SiteBuilding> { new Features.Sites.Dto.SiteBuilding { Kind = Features.Sites.Dto.SiteBuilding.KindStorage } };
                    site.StoredItems = new Dictionary<string, int> { ["Steel"] = 10 };

                    bool memberDemolish = Features.Sites.SiteStore.RemoveBuilding(s.member, tile, 0).ok;
                    bool memberCancel = Features.Sites.SiteStore.Cancel(s.member, tile).ok;
                    bool officerOverGoods = Features.Sites.SiteStore.Cancel(s.officer, tile).ok;
                    bool goodsKept = Features.Sites.SiteStore.SiteForTest(tile)?.StoredItems?["Steel"] == 10;
                    Features.Sites.SiteStore.SiteForTest(tile).StoredItems.Clear();
                    bool memberCancelEmpty = Features.Sites.SiteStore.Cancel(s.member, tile).ok;
                    bool officerDemolish = Features.Sites.SiteStore.RemoveBuilding(s.officer, tile, 0).ok;
                    bool officerCancel = Features.Sites.SiteStore.Cancel(s.officer, tile).ok;

                    Features.Sites.SiteStore.InsertSiteForTest(mine, s.member, 4);
                    bool personal = Features.Sites.SiteStore.Cancel(s.member, mine).ok;

                    bool pass = !memberDemolish && !memberCancel && !memberCancelEmpty && !officerOverGoods && goodsKept && officerDemolish && officerCancel && personal;
                    return (pass, $"memberDemolish={memberDemolish} memberCancel={memberCancel}/{memberCancelEmpty} officerOverGoods={officerOverGoods} "
                                + $"goodsKept={goodsKept} officerDemolish={officerDemolish} officerCancel={officerCancel} ownPersonal={personal}");
                }
                finally
                {
                    Features.Sites.SiteStore.RemoveSiteForTest(tile);
                    Features.Sites.SiteStore.RemoveSiteForTest(mine);
                    Drop(s);
                }
            });
        }

        // Each way a client's deposit count could be trusted: uncapped with a preflight, summed after negatives,
        // parked unchecked, no cooldown.
        private static void ItemDepositClaims(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            long InVault(string who)
            {
                Features.Treasury.Dto.TreasurySnapshot s = TreasuryStore.GetSnapshotFor(who);
                long n = 0;
                foreach (int q in s.Items.Values) n += q;
                foreach (Items.KmhThingPayload p in s.ItemPayloads) n += p.StackCount;
                return n;
            }
            // Named as every supported client names its deposits, so each check reaches the guard it is about.
            void Send(ServerClient c, object data)
            {
                Newtonsoft.Json.Linq.JObject named = Newtonsoft.Json.Linq.JObject.FromObject(data);
                if (named["txn_id"] == null) named["txn_id"] = Guid.NewGuid().ToString("N");
                Features.Treasury.TreasuryHandler.DepositItemForTest(c, SubProtocol.KmhEnvelope.ParseForTest(named));
            }
            object Stack(string def, int n) => new { def_name = def, stack_count = n, scribe_xml = "" };

            Check("Item deposits: approved saved gear the server has no room for is held for staff once, never lost; unapproved is just refused", () =>
            {
                string user = Fresh("room");
                ServerClient c = Client(user);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                long? hadLimit = TreasuryStore.ServerSavedLimitForTest;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) => { };
                int HeldItems() => Features.Recovery.RecoveryStore.ForUser(user).Count(r => r.Kind == "item");
                try
                {
                    Features.Treasury.TreasuryAccess.Grant(user, DateTime.UtcNow.Ticks);
                    TreasuryStore.ServerSavedLimitForTest = 0;
                    string token = Features.Treasury.TreasuryHandler.IssuePreflightForTest(c, user, "item", 0, "Gun_Revolver", 2);
                    object deposit = new { item_def_name = "Gun_Revolver", qty = 2, deposit_token = token, txn_id = "room-" + user,
                                           payloads = new[] { Stack("Gun_Revolver", 1), Stack("Gun_Revolver", 1) } };
                    Send(c, deposit);
                    int held = HeldItems();
                    Send(c, deposit);
                    int resent = HeldItems();
                    Send(c, new { item_def_name = "Gun_Revolver", qty = 1, payloads = new[] { Stack("Gun_Revolver", 1) } });
                    int unapproved = HeldItems();
                    int pending = TreasuryStore.UnconfirmedDepositCount(user);
                    bool ok = held == 2 && resent == 2 && unapproved == 2 && InVault(user) == 0 && pending == 0;
                    return (ok, $"approved held={held}, after a resend={resent}, after an unapproved one={unapproved}, vault={InVault(user)}, pending={pending}");
                }
                finally
                {
                    TreasuryStore.ServerSavedLimitForTest = hadLimit;
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Features.Recovery.RecoveryStore.ClearUser(user);
                    TreasuryStore.PurgeOwnerForTest(user);
                }
            });

            Check("Item deposits: fabricated stack counts are refused, never stored, parked or pended", () =>
            {
                string user = Fresh("idep");
                ServerClient c = Client(user);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) => { };
                try
                {
                    Features.Treasury.TreasuryAccess.Grant(user, DateTime.UtcNow.Ticks);
                    int cap = Features.Economy.EconomyConfig.Current.Treasury.MaxItemDepositQtyPerTx;
                    string token = Features.Treasury.TreasuryHandler.IssuePreflightForTest(c, user, "item", 0, "Plasteel", 1);
                    Send(c, new { item_def_name = "Plasteel", qty = 1, deposit_token = token, payloads = new[] { Stack("Plasteel", 2_000_000_000) } });
                    long afterToken = InVault(user);
                    Send(c, new { item_def_name = "Plasteel", qty = 1, payloads = new[] { Stack("Plasteel", 2_000_000_000), Stack("Plasteel", -1_999_999_999) } });
                    long afterNegative = InVault(user);
                    Send(c, new { item_def_name = "Plasteel", qty = 1, payloads = new[] { Stack("Plasteel", int.MaxValue), Stack("Plasteel", int.MaxValue) } });
                    long afterWrap = InVault(user);
                    var many = new object[Features.Treasury.TreasuryHandler.MaxPayloadsPerDeposit + 1];
                    for (int i = 0; i < many.Length; i++) many[i] = Stack("Steel", 1);
                    Send(c, new { item_def_name = "Steel", qty = many.Length, payloads = many });
                    long afterMany = InVault(user);

                    // With the cooldown armed the gate fails, and the claim must not be parked in Recovery as-is.
                    Features.Economy.EconomyAccess.RecordAction(user, false);
                    Send(c, new { item_def_name = "Steel", qty = cap > 0 ? cap + 1 : int.MaxValue });
                    Send(c, new { item_def_name = "Gun_ChargeRifle", qty = 1 });
                    int held = Features.Recovery.RecoveryStore.HeldCountFor(user);
                    int pending = TreasuryStore.UnconfirmedDepositCount(user);

                    bool pass = afterToken == 0 && afterNegative == 0 && afterWrap == 0 && afterMany == 0 && held == 0 && pending == 0;
                    return (pass, $"vault token={afterToken} negative={afterNegative} wrap={afterWrap} many={afterMany}; held={held} pending={pending}");
                }
                finally
                {
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    TreasuryStore.ResetPersonal(user);
                    Features.Recovery.RecoveryStore.ClearUser(user);
                }
            });

            // Silver sent as an item would skip the silver deposit fee and MaxPersonalSilver, compact or full-state.
            Check("Item deposits: silver offered as an item, compact or full-state, is refused at preflight and at deposit and lands nowhere", () =>
            {
                string user = Fresh("idep");
                ServerClient c = Client(user);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) => { };
                try
                {
                    Features.Treasury.TreasuryAccess.Grant(user, DateTime.UtcNow.Ticks);
                    bool compactOk = Features.Treasury.TreasuryHandler.ItemPreflightForTest(user, "Silver", 500, false, out string why1, out bool retry1);
                    bool payloadOk = Features.Treasury.TreasuryHandler.ItemPreflightForTest(user, "Silver", 500, true, out string why2, out bool retry2);
                    Send(c, new { item_def_name = "Silver", qty = 500 });
                    long afterCompact = InVault(user);
                    Send(c, new { item_def_name = "Silver", qty = 500, payloads = new[] { Stack("Silver", 500) } });
                    long afterPayload = InVault(user);
                    long silver = TreasuryStore.GetPersonalSilver(user);
                    int held = Features.Recovery.RecoveryStore.HeldCountFor(user);
                    bool preflightRefused = !compactOk && !payloadOk && !retry1 && !retry2
                                            && why1 == Items.KmhItemSafety.SilverAsItemRefusal && why2 == why1;
                    bool pass = preflightRefused && afterCompact == 0 && afterPayload == 0 && silver == 0 && held == 0
                             && TreasuryStore.UnconfirmedDepositCount(user) == 0;
                    return (pass, $"preflightRefused={preflightRefused} (retryAsPayload={retry1}) vaultAfterCompact={afterCompact} "
                                + $"vaultAfterPayload={afterPayload} silver={silver} held={held}");
                }
                finally
                {
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    TreasuryStore.ResetPersonal(user);
                    Features.Recovery.RecoveryStore.ClearUser(user);
                }
            });

            Check("Item deposits: an honest one still lands, and it arms the deposit cooldown", () =>
            {
                string user = Fresh("idep");
                ServerClient c = Client(user);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) => { };
                try
                {
                    if (Features.Economy.EconomyAccess.Policy.DepositCooldownSec <= 0) return (false, "no deposit cooldown configured - cannot check");
                    Features.Treasury.TreasuryAccess.Grant(user, DateTime.UtcNow.Ticks);
                    Send(c, new { item_def_name = "Steel", qty = 10, txn_id = Guid.NewGuid().ToString("N") });
                    // Held for the game's save (or stored at once where the owner turned that hold off).
                    long stored = InVault(user);
                    int pending = TreasuryStore.UnconfirmedDepositCount(user);
                    bool cooling = Features.Economy.EconomyAccess.OnCooldown(user, false, out int left);
                    return ((stored == 10 || pending == 1) && cooling, $"stored={stored} pending={pending} cooldownArmed={cooling} ({left}s)");
                }
                finally
                {
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    TreasuryStore.DiscardPendingForTest(user);
                    TreasuryStore.ResetPersonal(user);
                    Features.Recovery.RecoveryStore.ClearUser(user);
                }
            });
        }

        // A pushed label could turn Silver into a site output; escrow for a segment someone else built could vanish;
        // an unpaid world quest could burn its house-pool reserve.
        private static void ValueLeaks(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Item labels: the first label seen for a def is kept, and Silver is never a site output", () =>
            {
                string def = "KmhSelftestDef" + Guid.NewGuid().ToString("N").Substring(0, 8);
                Features.ItemLabels.ItemLabelCache.Apply(new Dictionary<string, string> { [def] = "honest thing" });
                Features.ItemLabels.ItemLabelCache.Apply(new Dictionary<string, string> { [def] = "wood" });
                string label = Features.ItemLabels.ItemLabelCache.LabelFor(def);
                bool silverAsWood = Features.Sites.SiteOutputRules.Classify("Silver", "wood").IsAllowed;
                bool silverAsItself = Features.Sites.SiteOutputRules.Classify("Silver", "silver").IsAllowed;
                bool steel = Features.Sites.SiteOutputRules.Classify("Steel", "steel").IsAllowed;
                return (label == "honest thing" && !silverAsWood && !silverAsItself && steel,
                        $"label='{label}' silverAsWood={silverAsWood} silver={silverAsItself} steelStillAllowed={steel}");
            });

            // The cached label is whichever language (or modified client) reached the server first.
            Check("Site rules: built-in tiers and markers read the defName, never the label; owner lists match a label but cannot unlock a complex item by one", () =>
            {
                Features.Sites.SitesConfig sc = Features.Sites.SitesConfig.Current;
                Features.Sites.SiteOutput had = sc.Output;
                try
                {
                    Features.Sites.SiteOutputTier[] tiers = Features.Sites.SiteOutputTier.Defaults();
                    tiers[0].AllowedDefNames = new[] { "kmh selftest friendly", "Gun_KmhSelftestOwned" };
                    tiers[1].BlockedDefNames = new[] { "kmh selftest banned" };
                    sc.Output = new Features.Sites.SiteOutput { AllowExplicitComplex = true, Tiers = tiers };
                    Features.Sites.SiteOutputClass C(string def, string label) => Features.Sites.SiteOutputRules.Classify(def, label);
                    int tierByLabel = C("RawKmhSelftest", "plasteel").TierNumber;
                    bool markerByLabel = !C("RawKmhSelftest", "bionic relic").IsAllowed;
                    bool markerByDef = !C("Meat_Thrumbo", "carne").IsAllowed;
                    bool ownerBlockByLabel = !C("RawKmhSelftest", "kmh selftest banned").IsAllowed;
                    bool complexByLabel = C("Gun_KmhSelftest", "kmh selftest friendly").IsAllowed;
                    bool complexByDef = C("Gun_KmhSelftestOwned", "anything").IsAllowed;
                    bool ok = tierByLabel == 1 && !markerByLabel && markerByDef && ownerBlockByLabel && !complexByLabel && complexByDef;
                    return (ok, $"tierWithPlasteelLabel={tierByLabel} blockedByLabelMarker={markerByLabel} thrumboBlockedByDef={markerByDef} "
                              + $"ownerBlockByLabel={ownerBlockByLabel} complexUnlockedByLabel={complexByLabel} complexUnlockedByDef={complexByDef}");
                }
                finally { sc.Output = had; }
            });

            Check("Roadworks: escrow for a segment someone else built first goes back when the project finishes, once", () =>
            {
                string owner = Fresh("road");
                string tier = Features.Roadworks.RoadTiers.Trail;
                int per = Features.Roadworks.RoadTiers.SilverPerSegment(tier);
                if (per <= 0) return (false, "trail segments cost nothing in this config - cannot check");
                int t0 = 8_000_000 + new Random().Next(0, 900_000);
                var a = new Features.Roadworks.Dto.RoadTile { TileId = t0 };
                var b = new Features.Roadworks.Dto.RoadTile { TileId = t0 + 1 };
                var c = new Features.Roadworks.Dto.RoadTile { TileId = t0 + 2 };
                long id = 9_000_000_000 + t0;
                var built = new Features.Roadworks.Dto.RoadSegment { A = a, B = b, Tier = tier, OwnerUsername = "someone else" };
                try
                {
                    Features.Roadworks.RoadworksStore.InsertSegmentForTest(built);
                    Features.Roadworks.RoadworksStore.InsertProjectForTest(new Features.Roadworks.Dto.RoadProject
                    {
                        Id = id, OwnerUsername = owner, Tier = tier, Route = new List<Features.Roadworks.Dto.RoadTile> { a, b, c },
                        EscrowSilver = 2 * per, EscrowSilverSpent = 0,
                    });
                    int laid = Features.Roadworks.RoadworksStore.AdvanceProject(id, 1000);
                    var p = Features.Roadworks.RoadworksStore.ProjectForTest(id);
                    long refunded = TreasuryStore.GetPersonalSilver(owner);
                    long again = Features.Roadworks.RoadworksStore.RefundFinished();
                    long after = TreasuryStore.GetPersonalSilver(owner);
                    bool pass = laid == 1 && p?.State == Features.Roadworks.Dto.RoadProject.StateComplete
                             && refunded == per && again == 0 && after == per && p.EscrowSilverSpent == p.EscrowSilver;
                    return (pass, $"laid={laid} state={p?.State} refunded={refunded} (want {per}) second={again} after={after}");
                }
                finally
                {
                    Features.Roadworks.RoadworksStore.RemoveForTest(id, new[] { Features.Roadworks.RoadKeys.For(a, b), Features.Roadworks.RoadKeys.For(b, c) });
                    TreasuryStore.ResetPersonal(owner);
                }
            });

            Check("World quests: an unpaid self-reported completion returns its reserve, and none can be funded to begin with", () =>
            {
                string who = Fresh("wq");
                Features.World.WorldConfig saved = Features.World.WorldConfig.Current;
                try
                {
                    Features.World.WorldConfig.ApplyForTest(new Features.World.WorldConfig
                    { WorldQuests = new Features.World.WorldQuestSettings { PayForSelfReported = false } });
                    var made = Features.World.WorldEngine.CreateWorldQuest(Features.World.Dto.ServerQuestDto.KindCooperative,
                        Features.World.Dto.ServerQuestDto.ObjHunt, "Muffalo", 10, 5000, 60, "", "", "selftest");
                    bool refusedFunding = !made.ok && (made.reason ?? "").Contains("PayForSelfReported");

                    long poolBefore = Features.Marketplace.MarketplaceStore.HousePoolBalance();
                    var q = Features.World.WorldStore.CreateQuest(Features.World.Dto.ServerQuestDto.KindCooperative,
                        Features.World.Dto.ServerQuestDto.ObjHunt, "Muffalo", "selftest hunt", "probe", 10, 700, 60, reservedFromPool: 700);
                    Features.World.WorldEngine.ApplyContribution(who, q.Id, 10);
                    long returned = Features.Marketplace.MarketplaceStore.HousePoolBalance() - poolBefore;
                    long twice = Features.World.WorldStore.TakeUnpaidReserve(q.Id);
                    long paid = TreasuryStore.GetPersonalSilver(who);
                    if (returned > 0) Features.Marketplace.MarketplaceStore.TryDebitHousePool(returned, "selftest reserve undo");
                    bool pass = refusedFunding && returned == 700 && twice == 0 && paid == 0;
                    return (pass, $"fundingRefused={refusedFunding} ('{made.reason}') poolReturned={returned} second={twice} paid={paid}");
                }
                finally
                {
                    Features.World.WorldConfig.ApplyForTest(saved);
                    TreasuryStore.ResetPersonal(who);
                }
            });
        }

        // A want post must not debit before anything names it, nor a fill take goods with no marker or pay on no leg.
        // Each window is crashed into, then boot recovery runs for real.
        private static void WantCrashWindows(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            const int Qty = 5, Unit = 100;
            int SteelOf(string who, bool payload)
            {
                Features.Treasury.Dto.TreasurySnapshot s = TreasuryStore.GetSnapshotFor(who);
                int n = 0;
                if (payload) { foreach (Items.KmhThingPayload p in s.ItemPayloads) if (p.DefName == "Steel") n += p.StackCount; }
                else foreach (KeyValuePair<string, int> kv in s.Items) if (Util.ItemKey.Matches(kv.Key, "Steel", "", 0)) n += kv.Value;
                return n;
            }
            (long filled, long escrow, bool open) WantState(long id)
            {
                foreach (Features.WantBoard.Dto.WantDto w in Features.WantBoard.WantStore.AllForAdmin())
                    if (w.Id == id) return (w.QtyFilled, w.EscrowRemaining, true);
                return (0, 0, false);
            }
            int OpenRows(string a, string b)
            {
                int n = 0;
                foreach (Transactions.KmhTransaction t in Transactions.KmhTransactionRepository.Pending())
                    if (t.Player == a || t.Player == b || t.CounterPlayer == a || t.CounterPlayer == b) n++;
                return n;
            }

            foreach (bool payload in new[] { false, true })
            foreach (string phase in new[] { "taken", "legs-written", "fill-recorded", "goods-delivered", "taxes-taken" })
            {
                if (payload && phase == "taken") continue;
                Check($"Want fill: a crash at '{phase}' ({(payload ? "full-state" : "compact")}) recovers to one whole outcome, nothing lost or doubled", () =>
                {
                    string buyer = Fresh("wfb"), seller = Fresh("wfs");
                    try
                    {
                        if (!TreasuryStore.DepositSilver(buyer, 5000, "selftest seed")) return (false, "could not seed");
                        bool seeded = payload
                            ? TreasuryStore.DepositPayload(seller, new Items.KmhThingPayload { DefName = "Steel", StackCount = Qty, ScribeXml = "<thing><def>Steel</def></thing>" })
                            : TreasuryStore.DepositItem(seller, "Steel", Qty, "selftest seed");
                        if (!seeded) return (false, "could not seed the seller");
                        (long id, string why) = Features.WantBoard.WantStore.Post(buyer, "Steel", Qty, Unit, 1, "public", 0, "", allowComplex: payload);
                        if (id == 0) return (false, "post: " + why);

                        long house0 = Features.Marketplace.MarketplaceStore.HousePoolBalance();
                        long silver0 = TreasuryStore.GetPersonalSilver(buyer) + TreasuryStore.GetPersonalSilver(seller) + house0 + WantState(id).escrow;
                        int items0 = SteelOf(buyer, payload) + SteelOf(seller, payload);

                        Features.WantBoard.WantStore.AtFulfillPhaseForTest = p => { if (p == phase) throw new OperationCanceledException("died at " + p); };
                        try { Features.WantBoard.WantStore.Fulfill(seller, id, Qty); }
                        catch (OperationCanceledException) { }
                        finally { Features.WantBoard.WantStore.AtFulfillPhaseForTest = null; }
                        Transactions.KmhTransactionRepository.RecoverOnBoot();
                        Transactions.KmhPayloadTakeRecovery.RecoverOnBoot();

                        var (filled, escrow, open) = WantState(id);
                        long silver1 = TreasuryStore.GetPersonalSilver(buyer) + TreasuryStore.GetPersonalSilver(seller)
                                     + Features.Marketplace.MarketplaceStore.HousePoolBalance() + escrow;
                        int buyerSteel = SteelOf(buyer, payload), sellerSteel = SteelOf(seller, payload);
                        int rows = OpenRows(buyer, seller);
                        int takes = TreasuryStore.PendingTakesFor(seller).Count;
                        bool recorded = phase != "taken" && phase != "legs-written";
                        bool outcome = recorded
                            ? buyerSteel == Qty && sellerSteel == 0 && !open && TreasuryStore.GetPersonalSilver(seller) > 0
                            : sellerSteel == Qty && buyerSteel == 0 && open && filled == 0;
                        bool conserved = silver1 == silver0 && buyerSteel + sellerSteel == items0;
                        return (outcome && conserved && rows == 0 && takes == 0,
                                $"silver {silver0}->{silver1} steel buyer={buyerSteel} seller={sellerSteel} want open={open} filled={filled} "
                              + $"sellerSilver={TreasuryStore.GetPersonalSilver(seller)} openRows={rows} pendingTakes={takes}");
                    }
                    finally
                    {
                        Features.WantBoard.WantStore.AtFulfillPhaseForTest = null;
                        Features.WantBoard.WantStore.PurgeBuyer(buyer);
                        TreasuryStore.PurgeOwnerForTest(buyer);
                        TreasuryStore.PurgeOwnerForTest(seller);
                    }
                });
            }

            foreach (string phase in new[] { "debited", "saved" })
            {
                Check($"Want post: a crash at '{phase}' leaves the escrow in the vault or in the want, never neither or both", () =>
                {
                    string buyer = Fresh("wpb");
                    try
                    {
                        if (!TreasuryStore.DepositSilver(buyer, 5000, "selftest seed")) return (false, "could not seed");
                        long id = 0;
                        Features.WantBoard.WantStore.AtPostPhaseForTest = p => { if (p == phase) throw new OperationCanceledException("died at " + p); };
                        try { id = Features.WantBoard.WantStore.Post(buyer, "Steel", Qty, Unit, 1, "public", 0, "").id; }
                        catch (OperationCanceledException) { }
                        finally { Features.WantBoard.WantStore.AtPostPhaseForTest = null; }
                        Transactions.KmhTransactionRepository.RecoverOnBoot();

                        long vault = TreasuryStore.GetPersonalSilver(buyer);
                        long inWants = 0;
                        foreach (Features.WantBoard.Dto.WantDto w in Features.WantBoard.WantStore.AllForAdmin())
                            if (w.BuyerUsername == buyer) inWants += w.EscrowRemaining;
                        int rows = OpenRows(buyer, buyer);
                        return (vault + inWants == 5000 && rows == 0, $"vault={vault} inWants={inWants} openRows={rows}");
                    }
                    finally
                    {
                        Features.WantBoard.WantStore.AtPostPhaseForTest = null;
                        Features.WantBoard.WantStore.PurgeBuyer(buyer);
                        TreasuryStore.PurgeOwnerForTest(buyer);
                    }
                });
            }
        }

        // An auction bid, attachment or bounty that leaves the vault before anything names it is lost on a crash.
        private static void EscrowCrashWindows(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            int OpenRows(params string[] who)
            {
                int n = 0;
                foreach (Transactions.KmhTransaction t in Transactions.KmhTransactionRepository.Pending())
                    foreach (string w in who) if (t.Player == w || t.CounterPlayer == w) { n++; break; }
                return n;
            }
            void Recover()
            {
                Transactions.KmhTransactionRepository.RecoverOnBoot();
                Transactions.KmhPayloadTakeRecovery.RecoverOnBoot();
            }
            T Crash<T>(Action<Action<string>> arm, string phase, Func<T> act)
            {
                arm(p => { if (p == phase) throw new OperationCanceledException("died at " + p); });
                try { return act(); }
                catch (OperationCanceledException) { return default(T); }
                finally { arm(null); }
            }

            foreach (string phase in new[] { "bid-debited", "bid-saved" })
                Check($"Auction bid: a crash at '{phase}' leaves the bid in the vault or standing on the auction, never neither or both", () =>
                {
                    string seller = Fresh("abs"), bidder = Fresh("abb");
                    long auction = 0;
                    try
                    {
                        if (!TreasuryStore.DepositItem(seller, "Steel", 3, "selftest seed")) return (false, "could not seed");
                        if (!TreasuryStore.DepositSilver(bidder, 5000, "selftest seed")) return (false, "could not seed");
                        auction = Features.Auctions.AuctionStore.Post(seller, "Steel", "", 0, 3, 100, 10, 0, 24, "public").id;
                        if (auction == 0) return (false, "could not post an auction");
                        Crash<Features.Auctions.AuctionStore.BidResult>(h => Features.Auctions.AuctionStore.AtValuePhaseForTest = h, phase,
                            () => Features.Auctions.AuctionStore.Bid(bidder, auction, 400));
                        Recover();
                        long vault = TreasuryStore.GetPersonalSilver(bidder);
                        bool leads = Features.Auctions.AuctionStore.HighBidderIs(auction, bidder);
                        bool pass = leads ? vault == 4600 : vault == 5000;
                        return (pass && OpenRows(bidder) == 0, $"vault={vault} leads={leads} openRows={OpenRows(bidder)}");
                    }
                    finally
                    {
                        Features.Auctions.AuctionStore.AtValuePhaseForTest = null;
                        Features.Auctions.AuctionStore.PurgeUser(seller);
                        TreasuryStore.PurgeOwnerForTest(seller);
                        TreasuryStore.PurgeOwnerForTest(bidder);
                    }
                });

            Check("Auction bid: a lead that moved after the outbid was recorded refuses the bid, so the row never names the wrong player", () =>
            {
                string seller = Fresh("abs"), a = Fresh("aba"), b = Fresh("abb"), c = Fresh("abc");
                try
                {
                    if (!TreasuryStore.DepositItem(seller, "Steel", 3, "selftest seed")) return (false, "could not seed");
                    foreach (string u in new[] { a, b, c }) TreasuryStore.DepositSilver(u, 5000, "selftest seed");
                    long auction = Features.Auctions.AuctionStore.Post(seller, "Steel", "", 0, 3, 100, 10, 0, 24, "public").id;
                    Features.Auctions.AuctionStore.Bid(a, auction, 100);
                    bool fired = false;
                    Features.Auctions.AuctionStore.AtValuePhaseForTest = p =>
                    {
                        if (p != "outbid-recorded" || fired) return;
                        fired = true;
                        Features.Auctions.AuctionStore.Bid(c, auction, 150);
                    };
                    Features.Auctions.AuctionStore.BidResult rb;
                    try { rb = Features.Auctions.AuctionStore.Bid(b, auction, 500); }
                    finally { Features.Auctions.AuctionStore.AtValuePhaseForTest = null; }
                    long va = TreasuryStore.GetPersonalSilver(a), vb = TreasuryStore.GetPersonalSilver(b), vc = TreasuryStore.GetPersonalSilver(c);
                    bool pass = fired && !rb.Ok && Features.Auctions.AuctionStore.HighBidderIs(auction, c)
                             && va == 5000 && vb == 5000 && vc == 4850 && OpenRows(a, b, c) == 0;
                    return (pass, $"raceRan={fired} bOk={rb.Ok} a={va} b={vb} c={vc} cLeads={Features.Auctions.AuctionStore.HighBidderIs(auction, c)} openRows={OpenRows(a, b, c)}");
                }
                finally
                {
                    Features.Auctions.AuctionStore.AtValuePhaseForTest = null;
                    Features.Auctions.AuctionStore.PurgeUser(seller);
                    foreach (string u in new[] { seller, a, b, c }) TreasuryStore.PurgeOwnerForTest(u);
                }
            });

            foreach (string phase in new[] { "gear-named", "escrowed", "saved" })
                Check($"Mail send: a crash at '{phase}' leaves silver, items and gear with the sender or in the message, never neither or both", () =>
                {
                    string from = Fresh("mls"), to = Fresh("mlr");
                    try
                    {
                        if (!TreasuryStore.DepositSilver(from, 5000, "selftest seed")) return (false, "could not seed");
                        if (!TreasuryStore.DepositItem(from, "Steel", 10, "selftest seed")) return (false, "could not seed");
                        if (!TreasuryStore.DepositPayload(from, new Items.KmhThingPayload { DefName = "Gun_Revolver", StackCount = 1, ScribeXml = "<thing/>" })) return (false, "could not seed");
                        List<Items.KmhThingPayload> held = TreasuryStore.StoredPayloadsForTest(from);
                        if (held.Count != 1) return (false, "could not seed gear");
                        long fee = Features.Mail.MailConfig.Current.FeeFor(300);
                        var before = Features.Mail.MailStore.EscrowedTotalsForTest();
                        Crash<long>(h => Features.Mail.MailStore.AtSendPhaseForTest = h, phase, () =>
                            Features.Mail.MailStore.Send(from, to, "s", "b", 300, new Dictionary<string, int> { ["Steel"] = 4 },
                                new Dictionary<string, int> { [held[0].Fingerprint] = 1 }, out _, out _, out _));
                        Recover();
                        var after = Features.Mail.MailStore.EscrowedTotalsForTest();
                        long vault = TreasuryStore.GetPersonalSilver(from);
                        int steel = TreasuryStore.GetSnapshotFor(from).Items.TryGetValue("Steel", out int s) ? s : 0;
                        int gear = TreasuryStore.StoredPayloadsForTest(from).Count;
                        long inMail = after.Silver - before.Silver; int unitsInMail = after.Items - before.Items;
                        bool sent = inMail > 0;
                        bool pass = sent ? vault == 5000 - 300 - fee && steel == 6 && gear == 0 && inMail == 300 && unitsInMail == 5
                                         : vault == 5000 && steel == 10 && gear == 1 && inMail == 0 && unitsInMail == 0;
                        int takes = TreasuryStore.PendingTakesFor(from).Count;
                        return (pass && OpenRows(from) == 0 && takes == 0,
                                $"sent={sent} vault={vault} (fee {fee}) steel={steel} gear={gear} inMail={inMail}/{unitsInMail} openRows={OpenRows(from)} pendingTakes={takes}");
                    }
                    finally
                    {
                        Features.Mail.MailStore.AtSendPhaseForTest = null;
                        Features.Mail.MailStore.PurgeSender(from);
                        TreasuryStore.PurgeOwnerForTest(from);
                        TreasuryStore.PurgeOwnerForTest(to);
                    }
                });

            foreach (string phase in new[] { "debited", "saved" })
                Check($"Quest post: a crash at '{phase}' leaves the bounty in the vault or on the quest, never neither or both", () =>
                {
                    string poster = Fresh("qps");
                    try
                    {
                        if (!TreasuryStore.DepositSilver(poster, 5000, "selftest seed")) return (false, "could not seed");
                        Crash<long>(h => Features.Quests.QuestStore.AtPostPhaseForTest = h, phase, () =>
                            Features.Quests.QuestStore.Post(poster, Features.Quests.Dto.QuestEntry.KindDeliverItem, "public",
                                "selftest bounty", "Bring steel for the selftest please", 700, "Steel", 5, 24));
                        Recover();
                        long vault = TreasuryStore.GetPersonalSilver(poster);
                        int open = Features.Quests.QuestStore.OpenCountForTest(poster);
                        bool pass = open == 1 ? vault == 4300 : open == 0 && vault == 5000;
                        return (pass && OpenRows(poster) == 0, $"vault={vault} openQuests={open} openRows={OpenRows(poster)}");
                    }
                    finally
                    {
                        Features.Quests.QuestStore.AtPostPhaseForTest = null;
                        Features.Quests.QuestStore.PurgePoster(poster);
                        TreasuryStore.PurgeOwnerForTest(poster);
                    }
                });
        }

        // Transport limits: a peer that stops reading, unbounded op ids, identity-less traffic, unmetered fragments.
        private static void TransportLimits(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Op ids: a 60,000-character id is stored as a short key and still deduplicates", () =>
            {
                string huge = new string('x', 60_000) + Guid.NewGuid().ToString("N");
                string key = Security.KmhOpGuard.KeyOf("selftest.scope", "someone", huge);
                string other = Security.KmhOpGuard.KeyOf("selftest.scope", "someone", huge + "y");
                bool first = Security.KmhOpGuard.TryBegin("selftest.scope", "someone", huge);
                bool again = Security.KmhOpGuard.TryBegin("selftest.scope", "someone", huge);
                bool distinct = key != other;
                Security.KmhOpGuard.Release("selftest.scope", "someone", huge);
                return (key.Length < 200 && first && !again && distinct, $"keyLength={key.Length} first={first} repeat={again} distinct={distinct}");
            });

            Check("Router: a stream of bad messages logs one line per sender and reason, not one per message", () =>
            {
                var anon = new ServerClient(null, null, createListener: false);
                var other = new ServerClient(null, null, createListener: false);
                var named = Client(Fresh("lg"));
                bool first = SubProtocol.KmhRouter.MayLog(named, "malformed");
                bool repeat = SubProtocol.KmhRouter.MayLog(named, "malformed");
                bool otherReason = SubProtocol.KmhRouter.MayLog(named, "fragment");
                bool anonFirst = SubProtocol.KmhRouter.MayLog(anon, "not-logged-in");
                bool anonRepeat = SubProtocol.KmhRouter.MayLog(anon, "not-logged-in");
                bool otherConn = SubProtocol.KmhRouter.MayLog(other, "not-logged-in");
                string router = ReadSource(System.IO.Path.Combine("SubProtocol", "KmhRouter.cs")) ?? "";
                string intercept = ReadSource(System.IO.Path.Combine("SubProtocol", "Patches", "Patch_PM_Chat_KmhIntercept.cs")) ?? "";
                int Count(string s, string needle) { int n = 0, at = 0; while ((at = s.IndexOf(needle, at, StringComparison.Ordinal)) >= 0) { n++; at++; } return n; }
                bool wired = Count(router, "MayLog(client, \"") >= 4 && Count(intercept, "KmhRouter.MayLog(client, \"") >= 2;
                bool ok = first && !repeat && otherReason && anonFirst && !anonRepeat && otherConn && wired;
                return (ok, $"first={first} repeat={repeat} otherReason={otherReason} anon={anonFirst}/{anonRepeat} otherConn={otherConn} wired={wired}");
            });

            Check("Router: a connection with no account is metered as refused, not waved through", () =>
            {
                var anon = new ServerClient(null, null, createListener: false);
                var named = Client(Fresh("rt"));
                bool anonIn = SubProtocol.KmhRouter.AllowInboundForTest(anon, "kmh.chat.send");
                bool anonHs = SubProtocol.KmhRouter.AllowHandshakeForTest(anon);
                bool anonFrag = SubProtocol.KmhRouter.AllowFragmentForTest(anon);
                bool namedIn = SubProtocol.KmhRouter.AllowInboundForTest(named, "kmh.chat.send");
                string src = ReadSource(System.IO.Path.Combine("SubProtocol", "Patches", "Patch_PM_Chat_KmhIntercept.cs"));
                // The not-logged-in guard itself, not the reserved-name line that also reads the username.
                int guard = src?.IndexOf("if (string.IsNullOrEmpty(client?.GetData<UserFile>()?.Username))", StringComparison.Ordinal) ?? -1;
                int route = src?.IndexOf("KmhRouter.HandleInbound(", StringComparison.Ordinal) ?? -1;
                bool intercept = guard > 0 && route > guard;
                return (!anonIn && !anonHs && !anonFrag && namedIn && intercept,
                        $"anon inbound={anonIn} handshake={anonHs} fragment={anonFrag}; named inbound={namedIn}; intercept guards first={intercept}");
            });

            Check("Fragments: each chunk is metered per player, and an abandoned transfer is swept without a further chunk", () =>
            {
                var named = Client(Fresh("fr"));
                int allowed = 0;
                for (int i = 0; i < SubProtocol.KmhRouter.MaxFragmentsPerWindow + 5; i++)
                    if (SubProtocol.KmhRouter.AllowFragmentForTest(named)) allowed++;

                var asm = new SubProtocol.KmhFragments.Assembler();
                string body = new SubProtocol.KmhEnvelope("kmh.selftest.big", new { pad = new string('p', 80_000) }).Serialize();
                List<SubProtocol.KmhEnvelope> parts = SubProtocol.KmhFragments.Split("kmh.selftest.big", body, 16 * 1024);
                asm.Accept(SubProtocol.KmhEnvelope.TryParse(parts[0].Serialize()), out string why);
                int open = asm.OpenCount;
                SubProtocol.KmhFragments.Assembler.AgeForTest = TimeSpan.FromMinutes(5);
                int swept;
                try { swept = asm.PruneExpired(); }
                finally { SubProtocol.KmhFragments.Assembler.AgeForTest = TimeSpan.Zero; }

                var gone = new ServerClient(null, null, createListener: false);
                SubProtocol.KmhRouter.AddAssemblerForTest(gone);
                int before = SubProtocol.KmhRouter.AssemblerCountForTest;
                // The sweep's own step, not the whole expiry pass, which would settle other suites' leftovers.
                SubProtocol.KmhRouter.SweepFragments();
                int after = SubProtocol.KmhRouter.AssemblerCountForTest;
                bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Maintenance.ExpirySweeper", "Tick", 1, null).Contains("SweepFragments");

                bool pass = allowed == SubProtocol.KmhRouter.MaxFragmentsPerWindow && parts.Count > 1 && open == 1
                         && swept == 1 && asm.OpenCount == 0 && after < before && wired;
                return (pass, $"allowed={allowed}/{SubProtocol.KmhRouter.MaxFragmentsPerWindow + 5} parts={parts.Count} open={open} swept={swept} assemblers {before}->{after} expirySweepCallsIt={wired} {why}");
            });

            Check("API transport: a peer that stops reading times the write out and cannot hold other senders", () =>
            {
                string src = ReadSource(System.IO.Path.Combine("Features", "Transport", "KmhApiServer.cs"));
                if (src == null) return (false, "source not found beside the build - cannot check");
                bool timeout = src.Contains("client.SendTimeout = SendTimeoutMs;");
                bool boundedWrite = src.Contains("new CancellationTokenSource(SendTimeoutMs)") && src.Contains("Stream.WriteAsync(");
                bool capped = src.Contains("queued > MaxQueuedBytes") && src.Contains("KmhTransportStats.SlowPeerDropped()");
                bool noSendLock = !src.Contains("_sendLock") && !src.Contains("Stream.Write(");
                return (timeout && boundedWrite && capped && noSendLock && Features.Transport.KmhApiServer.SendTimeoutMs <= 30_000
                        && Features.Transport.KmhApiServer.ApiConn.MaxQueuedBytes <= 64L * 1024 * 1024,
                        $"sendTimeout={timeout} boundedWrite={boundedWrite} queueCapped={capped} noSharedSendLock={noSendLock}");
            });
        }

        // A new guild under a freed name must not inherit the old one's alliance offers, donations or private chat.
        private static void GuildNameReuse(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Guild names: a guild re-created under a freed name inherits no alliance, donation or chat", () =>
            {
                string a = Fresh("gna"), w = Fresh("gnw"), donor = Fresh("gnd"), impostor = Fresh("gni");
                string ga = "Alpha " + Guid.NewGuid().ToString("N").Substring(0, 6);
                string gw = "Wolves " + Guid.NewGuid().ToString("N").Substring(0, 6);
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(a, ga, out string why)) return (false, "seed A: " + why);
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(w, gw, out why)) return (false, "seed W: " + why);
                    GuildStore.SetOpenJoin(w, true, out _);
                    GuildStore.JoinGuild(donor, gw, out _);
                    if (!TreasuryStore.DepositSilver(donor, 1000, "selftest seed")) return (false, "could not seed");
                    bool proposed = GuildStore.SetRelationship(a, gw, Features.Guilds.Dto.GuildSnapshot.RelationAlliedRequested);
                    bool donated = GuildStore.DepositToGuild(donor, 400, out string dwhy, default, "selftest-don-" + Guid.NewGuid().ToString("N"));
                    Features.Chat.ChatStore.Post(w, Features.Chat.ChatChannels.Guild(gw), "the vault code is 1234", Guid.NewGuid().ToString("N"), "selftest", out _);
                    bool hadChat = Features.Chat.ChatStore.Recent(Features.Chat.ChatChannels.Guild(gw)).Count > 0;

                    GuildStore.Leave(donor, out _);
                    GuildStore.Leave(w, out _);
                    bool staleAfterDestroy = GuildStore.HasRelationshipForTest(ga, gw);
                    long donorBack = TreasuryStore.GetPersonalSilver(donor);
                    int donorPending = TreasuryStore.UnconfirmedDepositCount(donor);
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(impostor, gw, out why)) return (false, "re-create: " + why);
                    bool accepted = GuildStore.SetRelationship(impostor, ga, Features.Guilds.Dto.GuildSnapshot.RelationAllied);
                    bool allied = GuildStore.AreAllied(ga, gw);
                    int chat = Features.Chat.ChatStore.Recent(Features.Chat.ChatChannels.Guild(gw)).Count
                             + Features.Chat.ChatStore.Recent(Features.Chat.ChatChannels.Guild(gw.ToLowerInvariant())).Count;
                    long impostorVault = TreasuryStore.GetGuildSilver(gw);
                    bool toNowhere = GuildStore.SetRelationship(a, "Nobody " + Guid.NewGuid().ToString("N"), Features.Guilds.Dto.GuildSnapshot.RelationAlliedRequested);

                    bool pass = proposed && donated && hadChat && !staleAfterDestroy && !accepted && !allied && chat == 0
                             && donorBack == 1000 && donorPending == 0 && impostorVault == 0 && !toNowhere;
                    return (pass, $"proposed={proposed} donated={donated}{(donated ? "" : " (" + dwhy + ")")} hadChat={hadChat} staleAfterDestroy={staleAfterDestroy} | after reuse: accepted={accepted} allied={allied} "
                                + $"chatLeft={chat} donorSilver={donorBack} donorPending={donorPending} impostorVault={impostorVault} proposalToNoGuild={toNowhere}");
                }
                finally
                {
                    foreach (string u in new[] { impostor, donor, w, a }) GuildStore.Leave(u, out _);
                    foreach (string u in new[] { impostor, donor, w, a }) TreasuryStore.ResetPersonal(u);
                }
            });
        }

        private static void LegacyStaleAlliance(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Guild names: an alliance offer an older build left pointing at a free name is cleared when the name is taken", () =>
            {
                string a = Fresh("gla"), impostor = Fresh("gli");
                string ga = "Alpha " + Guid.NewGuid().ToString("N").Substring(0, 6);
                string ghost = "Ghost " + Guid.NewGuid().ToString("N").Substring(0, 6);
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(a, ga, out string why)) return (false, "seed: " + why);
                    GuildStore.InjectRelationshipForTest(ga, ghost, Features.Guilds.Dto.GuildSnapshot.RelationAlliedRequested);
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(impostor, ghost, out why)) return (false, "create: " + why);
                    bool accepted = GuildStore.SetRelationship(impostor, ga, Features.Guilds.Dto.GuildSnapshot.RelationAllied);
                    bool stale = GuildStore.HasRelationshipForTest(ga, ghost);
                    return (!accepted && !stale && !GuildStore.AreAllied(ga, ghost), $"accepted={accepted} staleLeft={stale}");
                }
                finally { GuildStore.Leave(impostor, out _); GuildStore.Leave(a, out _); }
            });
        }

        // A proposal must reach its receiver, and a broken alliance must not be restorable by one side alone.
        private static void AllianceConsent(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            const string Allied = Features.Guilds.Dto.GuildSnapshot.RelationAllied;
            const string Asked = Features.Guilds.Dto.GuildSnapshot.RelationAlliedRequested;
            const string None = Features.Guilds.Dto.GuildSnapshot.RelationNone;
            string Name(string tag) => tag + " " + Guid.NewGuid().ToString("N").Substring(0, 6);
            bool Lists(List<string> names, string guild) => names != null && names.Exists(n => string.Equals(n, guild, StringComparison.OrdinalIgnoreCase));
            string RelIn(string user, string guild)
                => GuildStore.BuildEnvelopeFor(user).Guild?.Relationships is Dictionary<string, string> d && d.TryGetValue(guild, out string v) ? v : None;

            Check("Alliances: the guild a proposal is sent to sees it and answers it; the proposer cannot accept its own", () =>
            {
                string a = Fresh("ala"), w = Fresh("alw");
                string ga = Name("Alpha"), gw = Name("Wolves");
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(a, ga, out string why)) return (false, "seed A: " + why);
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(w, gw, out why)) return (false, "seed W: " + why);
                    bool proposed = GuildStore.SetRelationship(a, gw, Asked);
                    bool receiverSees = Lists(GuildStore.BuildEnvelopeFor(w).Guild?.IncomingProposals, ga);
                    bool proposerSent = RelIn(a, gw) == Asked && !Lists(GuildStore.BuildEnvelopeFor(a).Guild?.IncomingProposals, gw);
                    bool selfAccept = GuildStore.SetRelationship(a, gw, Allied);
                    bool declined = GuildStore.SetRelationship(w, ga, None);
                    bool goneAfterDecline = !Lists(GuildStore.BuildEnvelopeFor(w).Guild?.IncomingProposals, ga) && !GuildStore.HasRelationshipForTest(ga, gw);
                    bool again = GuildStore.SetRelationship(a, gw, Asked);
                    bool accepted = GuildStore.SetRelationship(w, ga, Allied);
                    bool allied = GuildStore.AreAllied(ga, gw) && !Lists(GuildStore.BuildEnvelopeFor(w).Guild?.IncomingProposals, ga);
                    bool ok = proposed && receiverSees && proposerSent && !selfAccept && declined && goneAfterDecline && again && accepted && allied;
                    return (ok, $"proposed={proposed} receiverSees={receiverSees} proposerSeesSent={proposerSent} proposerAcceptedOwn={selfAccept} "
                              + $"declined={declined} clearedByDecline={goneAfterDecline} reproposed={again} accepted={accepted} allied={allied}");
                }
                finally { GuildStore.Leave(w, out _); GuildStore.Leave(a, out _); }
            });

            Check("Alliances: ending one ends it for both guilds, so neither can restore it alone", () =>
            {
                string a = Fresh("aea"), w = Fresh("aew");
                string ga = Name("Alpha"), gw = Name("Wolves");
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(a, ga, out string why)) return (false, "seed A: " + why);
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(w, gw, out why)) return (false, "seed W: " + why);
                    if (!GuildStore.SetRelationship(a, gw, Asked) || !GuildStore.SetRelationship(w, ga, Allied)) return (false, "could not ally");
                    bool broke = GuildStore.SetRelationship(a, gw, None);
                    bool otherSideEnded = !GuildStore.HasRelationshipForTest(gw, ga) && RelIn(w, ga) == None;
                    bool aAlone = GuildStore.SetRelationship(a, gw, Allied, out string aWhy);
                    bool wAlone = GuildStore.SetRelationship(w, ga, Allied, out _);
                    // Legacy state from older builds: one side broke, the other still says allied.
                    GuildStore.InjectRelationshipForTest(gw, ga, Allied);
                    bool legacyAlone = GuildStore.SetRelationship(a, gw, Allied, out _);
                    bool legacyShown = RelIn(w, ga) == Allied;
                    bool stillApart = !GuildStore.AreAllied(ga, gw);
                    bool fresh = GuildStore.SetRelationship(a, gw, Asked) && GuildStore.SetRelationship(w, ga, Allied) && GuildStore.AreAllied(ga, gw);
                    bool ok = broke && otherSideEnded && !aAlone && !wAlone && !legacyAlone && !legacyShown && stillApart && fresh;
                    return (ok, $"broke={broke} otherSideEnded={otherSideEnded} breakerRestoredAlone={aAlone} ({aWhy}) otherRestoredAlone={wAlone} "
                              + $"restoredOffLegacyHalf={legacyAlone} legacyHalfShownAsAlly={legacyShown} apart={stillApart} freshProposalWorks={fresh}");
                }
                finally { GuildStore.Leave(w, out _); GuildStore.Leave(a, out _); }
            });

            Check("Alliances: a name with stray spaces finds the guild, and an unknown one is not called gone", () =>
            {
                string a = Fresh("ana"), w = Fresh("anw");
                string ga = Name("Alpha"), gw = Name("Wolves");
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(a, ga, out string why)) return (false, "seed A: " + why);
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(w, gw, out why)) return (false, "seed W: " + why);
                    bool padded = GuildStore.SetRelationship(a, "  " + gw.ToLowerInvariant() + " ", Asked, out string padWhy);
                    bool sent = RelIn(a, gw) == Asked;
                    bool unknown = GuildStore.SetRelationship(a, "Nobody " + Guid.NewGuid().ToString("N").Substring(0, 6), Asked, out string unknownWhy);
                    bool honest = unknownWhy != null && unknownWhy.Contains("on this server") && !unknownWhy.Contains("any more");
                    bool ok = padded && sent && !unknown && honest;
                    return (ok, $"padded={padded} ({padWhy}) sent={sent} unknownRefused={!unknown} reason='{unknownWhy}'");
                }
                finally { GuildStore.Leave(w, out _); GuildStore.Leave(a, out _); }
            });

            Check("Alliances: diplomacy takes the SetRelationship capability, which Moderators and below lack", () =>
            {
                string a = Fresh("aca"), w = Fresh("acw"), mod = Fresh("acm"), off = Fresh("aco"), adm = Fresh("acd");
                string ga = Name("Alpha"), gw = Name("Wolves");
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(a, ga, out string why)) return (false, "seed A: " + why);
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(w, gw, out why)) return (false, "seed W: " + why);
                    if (!GuildStore.AddMember(mod, ga, Features.Guilds.Dto.GuildMemberDto.RankModerator)
                        || !GuildStore.AddMember(off, ga, Features.Guilds.Dto.GuildMemberDto.RankOfficer)
                        || !GuildStore.AddMember(adm, ga, Features.Guilds.Dto.GuildMemberDto.RankAdmin)) return (false, "could not seed ranks");
                    bool modDid = GuildStore.SetRelationship(mod, gw, Asked, out string modWhy);
                    bool offDid = GuildStore.SetRelationship(off, gw, Features.Guilds.Dto.GuildSnapshot.RelationHostile);
                    bool admDid = GuildStore.SetRelationship(adm, gw, Asked);
                    bool viaCapability = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Guilds.GuildStore", "SetRelationship", 6).Contains("Can")
                                      && !GuildPermissions.Can(Features.Guilds.Dto.GuildMemberDto.RankModerator, GuildCapability.SetRelationship);
                    bool ok = !modDid && !offDid && admDid && viaCapability;
                    return (ok, $"moderator={modDid} ({modWhy}) officer={offDid} admin={admDid} checkedByCapability={viaCapability}");
                }
                finally { foreach (string u in new[] { adm, off, mod, w, a }) GuildStore.Leave(u, out _); }
            });
        }

        // A claim that never expires and only the claimer can release lets one player hold every bounty for ever.
        private static void QuestClaimLocks(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Quests: one player's claims are capped, and a claim does not outlive the quest's expiry", () =>
            {
                string poster = Fresh("qlp"), griefer = Fresh("qlg");
                var ids = new List<long>();
                try
                {
                    if (!TreasuryStore.DepositSilver(poster, 5000, "selftest seed")) return (false, "could not seed");
                    int want = Features.Quests.QuestStore.MaxActiveClaims + 1;
                    for (int i = 0; i < want; i++)
                        ids.Add(Features.Quests.QuestStore.Post(poster, Features.Quests.Dto.QuestEntry.KindDeliverItem, "public",
                            "selftest lock " + i, "Bring steel for the selftest please", 10, "Steel", 1, 24));
                    if (ids.Contains(0)) return (false, "could not post the quests");
                    int claimed = 0;
                    foreach (long id in ids) if (Features.Quests.QuestStore.Claim(griefer, id)) claimed++;

                    long before = TreasuryStore.GetPersonalSilver(poster);
                    List<long> due = Features.Quests.QuestStore.CollectExpiredOpenIds(DateTime.UtcNow.AddDays(30).Ticks);
                    bool claimedDue = due.Contains(ids[0]);
                    bool expired = Features.Quests.QuestStore.ExpireQuest(ids[0], out _);
                    string admin = Features.Quests.QuestHandler.AdminCancel(ids[1]);
                    long after = TreasuryStore.GetPersonalSilver(poster);
                    bool pass = claimed == Features.Quests.QuestStore.MaxActiveClaims && claimedDue && expired
                             && !admin.Contains("not found") && after - before == 20;
                    return (pass, $"claimed={claimed}/{want} claimedQuestDue={claimedDue} expired={expired} admin='{admin}' refunded={after - before}");
                }
                finally
                {
                    Features.Quests.QuestStore.PurgePoster(poster);
                    TreasuryStore.PurgeOwnerForTest(poster);
                    TreasuryStore.PurgeOwnerForTest(griefer);
                }
            });
        }

        // Switching Config Enforcement on must not hold every player already online until they reconnect.
        private static void EnforcementSwitchOn(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Enforcement: switching it on or off never holds a player already admitted; a connection not yet admitted is held either way", () =>
            {
                var cfg = Features.Enforcement.EnforcementConfig.Current;
                bool had = cfg.Enabled;
                var online = Client(Fresh("enf"));
                var arriving = new ServerClient(null, null, createListener: false);
                arriving.GetData<UserFile>(new UserFile { Username = Fresh("enf") });
                try
                {
                    cfg.Enabled = false;
                    bool offOnline = Features.Enforcement.EnforcementAdmission.IsHeld(online), offArriving = Features.Enforcement.EnforcementAdmission.IsHeld(arriving);
                    cfg.Enabled = true;
                    bool onOnline = Features.Enforcement.EnforcementAdmission.IsHeld(online), onArriving = Features.Enforcement.EnforcementAdmission.IsHeld(arriving);
                    return (!offOnline && !onOnline && offArriving && onArriving,
                            $"admitted held off/on={offOnline}/{onOnline} not yet admitted held off/on={offArriving}/{onArriving}");
                }
                finally { cfg.Enabled = had; }
            });
        }

        // A boom boost paid on the asking price lets two accounts trading one unit at the ceiling drain the house pool.
        private static void WashTradeBoost(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Sale boost: a boom scales on the goods' trusted worth, not on the price two players agree", () =>
            {
                string def = "KmhSelftestBoom" + Guid.NewGuid().ToString("N").Substring(0, 6);
                Features.ItemLabels.ItemLabelCache.OwnerSetValue(def, 10);
                Features.Marketplace.MarketplaceStore.TryCreditHousePool(1_000_000, "selftest seed");
                using (Features.World.WorldStore.BoomForTest(def, 1.5))
                {
                    var wash = Features.Economy.SaleSplit.Compute(Fresh("bs"), def, 100_000, demandDrift: false, worldPayoutEvents: true, units: 1);
                    var noUnits = Features.Economy.SaleSplit.Compute(Fresh("bs"), def, 100_000, demandDrift: false, worldPayoutEvents: true);
                    bool capped = wash.PoolBoost > 0 && wash.PoolBoost <= 5;
                    Features.Marketplace.MarketplaceStore.TryDebitHousePool(1_000_000, "selftest seed returned");
                    return (capped && noUnits.PoolBoost == 0, $"washBoost={wash.PoolBoost} (worth 10 x 1 at 1.5x) boostWithoutUnits={noUnits.PoolBoost}");
                }
            });

            Check("Sale boost: one seller's boom boost stops at the daily allowance, which survives a reload; another seller keeps theirs", () =>
            {
                string def = "KmhSelftestBoom" + Guid.NewGuid().ToString("N").Substring(0, 6);
                string a = Fresh("ba"), b = Fresh("bb"), c = Fresh("bc");
                Features.ItemLabels.ItemLabelCache.OwnerSetValue(def, 1000);
                Features.Economy.EconomyConfig pinned = KmhDeepCopy.Of(Features.Economy.EconomyConfig.Current);
                pinned.Marketplace.BoomBoostMaxPerSellerPerDay = 300;
                Features.Economy.EconomyConfig prev = Features.Economy.EconomyConfig.ApplyForTest(pinned);
                long prior = Features.Marketplace.MarketplaceStore.HousePoolBalance();
                Features.Marketplace.MarketplaceStore.TryCreditHousePool(1_000_000, "selftest seed");
                long pool0 = Features.Marketplace.MarketplaceStore.HousePoolBalance();
                try
                {
                    long Round(string seller)
                    {
                        var s = Features.Economy.SaleSplit.Compute(seller, def, 1000, demandDrift: false, worldPayoutEvents: true, units: 1);
                        return s.CommitBoost("selftest boom round") ? s.PoolBoost : -1;
                    }
                    long aTotal = 0, bFirst;
                    using (Features.World.WorldStore.BoomForTest(def, 1.5))
                    {
                        for (int i = 0; i < 6; i++) aTotal += Round(a);
                        Features.Marketplace.MarketplaceStore.SaveToDisk();
                        Features.Marketplace.MarketplaceStore.LoadFromDisk();
                        aTotal += Round(a);
                        bFirst = Round(b);
                    }
                    // The commit re-checks the allowance, so a split planned before another sale spent it is refused there.
                    var stale = new Features.Economy.SaleSplit { BuyerCharge = 1000, SellerPayout = 1400, PoolBoost = 400, Seller = c };
                    bool staleRefused = !stale.CommitBoost("selftest over-allowance commit") && stale.PoolBoost == 0 && stale.Balances;
                    long drawn = pool0 - Features.Marketplace.MarketplaceStore.HousePoolBalance();
                    bool ok = aTotal == 300 && bFirst == 300 && staleRefused && drawn == 600
                           && Features.Marketplace.MarketplaceStore.BoostPaidTodayForTest(a) == 300;
                    return (ok, $"sellerA={aTotal} over 7 rounds (allowance 300) sellerB={bFirst} staleCommitRefused={staleRefused} poolDrawn={drawn}");
                }
                finally
                {
                    Features.Economy.EconomyConfig.ApplyForTest(prev);
                    Features.Marketplace.MarketplaceStore.TryDebitHousePool(Math.Max(0, Features.Marketplace.MarketplaceStore.HousePoolBalance() - prior), "selftest seed returned");
                }
            });
        }

        // A memory-edited client can bank silver and goods at will, so deposits are capped server-side per day.
        private static void EconomyContainment(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Features.Economy.EconomyConfig Pin(long daily, long newDaily, int hours)
            {
                Features.Economy.EconomyConfig pinned = KmhDeepCopy.Of(Features.Economy.EconomyConfig.Current);
                pinned.AntiCheat.DailyDepositLimit = daily;
                pinned.AntiCheat.NewPlayerDailyDepositLimit = newDaily;
                pinned.AntiCheat.NewPlayerHours = hours;
                pinned.AntiCheat.AlertStaff = true;
                return Features.Economy.EconomyConfig.ApplyForTest(pinned);
            }
            SubProtocol.KmhEnvelope Env(object data) => SubProtocol.KmhEnvelope.ParseForTest(data);

            Check("Deposit limit: a new account gets the new-player limit, an established one the daily limit, a simulated one no exemption", () =>
            {
                string fresh = Fresh("dlnew"), old = Fresh("dlold"), sim = Fresh("dlsim");
                var prev = Pin(1000, 100, 10);
                try
                {
                    Features.PlayerStats.PlayerStatsStore.SetConnectedSecondsForTest(old, 10 * 3600);
                    Features.PlayerStats.PlayerStatsStore.SetConnectedSecondsForTest(fresh, 10 * 3600 - 1);
                    long lNew = KmhEconomyGuard.LimitFor(fresh, out bool nNew);
                    long lOld = KmhEconomyGuard.LimitFor(old, out bool nOld);
                    long lSim;
                    using (Features.Simulation.SimulatedAccounts.UseForTest(new Features.Simulation.SimulatedAccountsFile { Accounts = new List<string> { sim } }))
                        lSim = KmhEconomyGuard.LimitFor(sim, out _);
                    bool ok = lNew == 100 && nNew && lOld == 1000 && !nOld && lSim == 100;
                    return (ok, $"new={lNew} ({nNew}) established={lOld} ({nOld}) simulated={lSim}");
                }
                finally
                {
                    Features.Economy.EconomyConfig.ApplyForTest(prev);
                    Features.PlayerStats.PlayerStatsStore.RemoveUser(fresh);
                    Features.PlayerStats.PlayerStatsStore.RemoveUser(old);
                }
            });

            Check("Deposit limit: the last 24 hours count, older deposits and other accounts do not, and a staff allowance adds room", () =>
            {
                string a = Fresh("dlwin"), b = Fresh("dlwin");
                var prev = Pin(1000, 100, 10);
                const long t0 = 1_800_000_000;
                try
                {
                    KmhEconomyGuard.NowForTest = t0 - 24 * 3600; KmhEconomyGuard.Record(a, 70);
                    KmhEconomyGuard.NowForTest = t0 - 3600;      KmhEconomyGuard.Record(a, 30);
                    KmhEconomyGuard.NowForTest = t0;             KmhEconomyGuard.Record(a, 20); KmhEconomyGuard.Record(b, 900);
                    long used = KmhEconomyGuard.DepositedLast24h(a);
                    bool refused = !KmhEconomyGuard.AllowsDeposit(a, 60, 0, "selftest", KmhEconomyGuard.AtPreflight, out string why);
                    KmhEconomyGuard.Allow(a, 20, 24, "selftest", out _);
                    bool roomAfterAllow = KmhEconomyGuard.AllowsDeposit(a, 60, 0, "selftest", KmhEconomyGuard.AtPreflight, out _);
                    bool ok = used == 50 && refused && (why ?? "").Contains("daily deposit limit") && roomAfterAllow;
                    return (ok, $"used={used} (want 50) refused 50+60 of 100={refused} allowance made room={roomAfterAllow}");
                }
                finally { Features.Economy.EconomyConfig.ApplyForTest(prev); KmhEconomyGuard.ResetForTest(); }
            });

            Check("Deposit limit: preflight refuses past the limit, counting approvals still in flight", () =>
            {
                string u = Fresh("dlpre");
                var prev = Pin(1000, 100, 10);
                try
                {
                    bool alone = TreasuryHandler.SilverPreflightForTest(u, 90, out _);
                    TreasuryHandler.IssuePreflightForTest(Client(u), u, "silver", 70, "", 0);
                    bool inFlight = TreasuryHandler.SilverPreflightForTest(u, 40, out string why);
                    TreasuryHandler.ReapPreflightForTest();   // the test session is not live, so its approval lapses
                    bool lapsed = TreasuryHandler.SilverPreflightForTest(u, 40, out _);
                    bool ok = alone && !inFlight && (why ?? "").Contains("daily deposit limit") && lapsed;
                    return (ok, $"90 alone={alone} 40 beside 70 in flight={inFlight} ({why}) 40 after it lapsed={lapsed}");
                }
                finally { Features.Economy.EconomyConfig.ApplyForTest(prev); TreasuryHandler.ReapPreflightForTest(); KmhEconomyGuard.ResetForTest(); }
            });

            Check("Deposit cooldown: an approval not yet spent counts as its start, and nothing changes without a cooldown", () =>
            {
                string u = Fresh("dlcd");
                var prev = Pin(100_000, 100_000, 0);
                try
                {
                    Features.Economy.EconomyConfig withCd = KmhDeepCopy.Of(Features.Economy.EconomyConfig.Current);
                    withCd.EconomyMode = "Custom";
                    withCd.Custom.DepositCooldownSeconds = 60;
                    Features.Economy.EconomyConfig.ApplyForTest(withCd);
                    TreasuryHandler.IssuePreflightForTest(Client(u), u, "silver", 10, "", 0);
                    bool held = !TreasuryHandler.SilverPreflightForTest(u, 10, out string why) && (why ?? "").Contains("not arrived");
                    Features.Economy.EconomyConfig noCd = KmhDeepCopy.Of(withCd);
                    noCd.Custom.DepositCooldownSeconds = 0;
                    Features.Economy.EconomyConfig.ApplyForTest(noCd);
                    bool freeWithout = TreasuryHandler.SilverPreflightForTest(u, 10, out _);
                    return (held && freeWithout, $"withCooldownSecondHeld={held} ({why}) withoutCooldownAllowed={freeWithout}");
                }
                finally { Features.Economy.EconomyConfig.ApplyForTest(prev); TreasuryHandler.ReapPreflightForTest(); KmhEconomyGuard.ResetForTest(); }
            });

            Check("Deposit limit: a zero or negative preflight is refused, and an approval of one never offsets real approvals", () =>
            {
                string u = Fresh("dlneg");
                var prev = Pin(1000, 100, 10);
                try
                {
                    bool negRefused = !TreasuryHandler.SilverPreflightForTest(u, -2_000_000_000, out string negWhy);
                    bool zeroRefused = !TreasuryHandler.SilverPreflightForTest(u, 0, out _);
                    bool itemRefused = !TreasuryHandler.ItemPreflightForTest(u, "Steel", -5, false, out _, out _);
                    // As an approval issued before this check existed would be.
                    TreasuryHandler.IssuePreflightForTest(Client(u), u, "silver", -2_000_000_000, "", 0);
                    bool notNegative = TreasuryHandler.ReservedValueForTest(u) == 0;
                    TreasuryHandler.IssuePreflightForTest(Client(u), u, "silver", 70, "", 0);
                    bool stillCounted = !TreasuryHandler.SilverPreflightForTest(u, 40, out string why);
                    bool ok = negRefused && zeroRefused && itemRefused && notNegative && stillCounted && (why ?? "").Contains("daily deposit limit");
                    return (ok, $"-2e9 refused={negRefused} ({negWhy}), 0 refused={zeroRefused}, item x-5 refused={itemRefused}; "
                              + $"-2e9 approval reserves 0={notNegative}; 40 beside -2e9 and 70 in flight refused={stillCounted} ({why})");
                }
                finally { Features.Economy.EconomyConfig.ApplyForTest(prev); TreasuryHandler.ReapPreflightForTest(); KmhEconomyGuard.ResetForTest(); }
            });

            Check("Maintenance and start-up: a quest-site sync the game sent on its own is refused without a notice; a player's own write still gets one", () =>
            {
                ServerClient c = Client(Fresh("qsgate"));
                bool wasActive = KmhMaintenanceGate.IsActive;
                KmhReadyState wasState = KmhReadiness.State;
                var notices = new List<string>();
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) => { if (k == SubProtocol.KmhProtocol.Kind.Notice) notices.Add(Newtonsoft.Json.JsonConvert.SerializeObject(d)); };
                SubProtocol.KmhEnvelope Make(string kind) { var e = SubProtocol.KmhEnvelope.ParseForTest(new { tiles = new[] { 7 }, layers = new[] { 0 } }); e.Kind = kind; return e; }
                string gated = Features.FeaturesConfig.Current.FirstDisabled(Features.FeaturesConfig.FeaturesForKind(SubProtocol.KmhProtocol.Kind.QuestSiteSync));
                var counts = new List<int>();
                try
                {
                    KmhReadiness.ResetForTest(KmhReadyState.Ready);
                    foreach (bool starting in new[] { true, false })
                    {
                        if (starting) KmhReadiness.ResetForTest(KmhReadyState.Recovering);
                        else { KmhReadiness.ResetForTest(KmhReadyState.Ready); KmhMaintenanceGate.EnterOwner(); }
                        SubProtocol.KmhRouter.Redeliver(c, Make(SubProtocol.KmhProtocol.Kind.QuestSiteSync), false);
                        counts.Add(notices.Count);
                        SubProtocol.KmhRouter.Redeliver(c, Make("kmh.selftest.player-write"), false);
                        counts.Add(notices.Count);
                        if (!starting && !wasActive) KmhMaintenanceGate.ReleaseOwner();
                    }
                }
                finally
                {
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    KmhReadiness.ResetForTest(wasState);
                    if (!wasActive && KmhMaintenanceGate.IsActive) KmhMaintenanceGate.ReleaseOwner();
                }
                bool ok = gated == null && !wasActive && counts.Count == 4 && counts[0] == 0 && counts[1] == 1 && counts[2] == 1 && counts[3] == 2
                       && notices.TrueForAll(n => n.Contains("negative"));
                return (ok, $"feature gate {gated ?? "open"}; notices after start-up sync, write, maintenance sync, write: {string.Join(",", counts)}");
            });

            Check("Downgrade export: refused outside maintenance and while an approved deposit can still land", () =>
            {
                string user = Fresh("dgx");
                ServerClient c = Client(user);
                bool wasActive = KmhMaintenanceGate.IsActive;
                long now = DateTime.UtcNow.Ticks;
                string outside = wasActive ? "skipped (already in maintenance)" : AdminCommands.KmhServerCommands.LegacyExportBlocker(now);
                KmhMaintenanceGate.EnterOwner();
                try
                {
                    Features.Treasury.TreasuryHandler.IssuePreflightForTest(c, user, "silver", 10, "", 0);
                    string open = AdminCommands.KmhServerCommands.LegacyExportBlocker(now);
                    string later = AdminCommands.KmhServerCommands.LegacyExportBlocker(now + Features.Treasury.TreasuryHandler.LateWindow.Ticks + TimeSpan.FromMinutes(1).Ticks);
                    bool ok = (wasActive || (outside ?? "").Contains("maintenance on")) && (open ?? "").Contains("can still land") && later == null;
                    return (ok, $"outside maintenance: {outside ?? "allowed"} | approval open: {open ?? "allowed"} | after the late window: {later ?? "allowed"}");
                }
                finally { if (!wasActive) KmhMaintenanceGate.ReleaseOwner(); }
            });

            Check("Deposit: one sent without an approval and refused by the treasury gate is never parked in Recovery", () =>
            {
                string u = Fresh("dlpark");
                var prev = Pin(1000, 100, 10);
                Features.Economy.EconomyConfig cd = KmhDeepCopy.Of(Features.Economy.EconomyConfig.Current);
                cd.EconomyMode = "Custom";
                cd.Custom.DepositCooldownSeconds = 60;
                Features.Economy.EconomyConfig.ApplyForTest(cd);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) => { };
                try
                {
                    // On cooldown, so the gate refuses; an older build parked the claimed silver for an admin to "return".
                    Features.Economy.EconomyAccess.RecordAction(u, false);
                    bool onCooldown = Features.Economy.EconomyAccess.OnCooldown(u, false, out _);
                    TreasuryHandler.DepositSilverForTest(Client(u), Env(new { amount = 50, txn_id = "dlpark" + Guid.NewGuid().ToString("N").Substring(0, 8) }));
                    int held = Features.Recovery.RecoveryStore.HeldCountFor(u);
                    long silver = TreasuryStore.GetPersonalSilver(u);
                    int pending = TreasuryStore.UnconfirmedDepositCount(u);
                    bool ok = onCooldown && held == 0 && silver == 0 && pending == 0;
                    return (ok, $"gate refusing (cooldown)={onCooldown} held={held} silver={silver} pending={pending}");
                }
                finally
                {
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Features.Economy.EconomyConfig.ApplyForTest(prev);
                    TreasuryHandler.ReapPreflightForTest();
                    TreasuryStore.PurgeOwnerForTest(u);
                    Features.Recovery.RecoveryStore.ClearUser(u);
                    KmhEconomyGuard.ResetForTest();
                }
            });

            Check("Deposit limit: two of one player's deposits racing between check and record cannot both fit", () =>
            {
                string u = Fresh("dlrace");
                var prev = Pin(1000, 100, 10);
                ServerClient c = Client(u);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) => { };
                var reached = new System.Threading.ManualResetEventSlim(false);
                var release = new System.Threading.ManualResetEventSlim(false);
                int calls = 0;
                try
                {
                    Features.Treasury.TreasuryAccess.Grant(u, DateTime.UtcNow.Ticks);
                    TreasuryHandler.AfterLimitCheckForTest = who =>
                    {
                        if (who != u || System.Threading.Interlocked.Increment(ref calls) != 1) return;
                        reached.Set(); release.Wait(5000);
                    };
                    var first = new System.Threading.Thread(() => TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 80, txn_id = "dlr" + Guid.NewGuid().ToString("N").Substring(0, 8) }))) { IsBackground = true };
                    var second = new System.Threading.Thread(() => TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 80, txn_id = "dlr" + Guid.NewGuid().ToString("N").Substring(0, 8) }))) { IsBackground = true };
                    first.Start();
                    if (!reached.Wait(5000)) return (false, "the first deposit never reached its limit check");
                    second.Start();
                    bool secondWaited = !second.Join(300);
                    release.Set();
                    first.Join(5000); second.Join(5000);
                    long counted = KmhEconomyGuard.DepositedLast24h(u);
                    int pending = TreasuryStore.UnconfirmedDepositCount(u);
                    bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Treasury.TreasuryHandler", "Register").Contains("PerUser");
                    bool ok = secondWaited && counted <= 100 && pending == 1 && wired;
                    return (ok, $"secondWaited={secondWaited} counted={counted} of 100 pending={pending} routerUsesLock={wired}");
                }
                finally
                {
                    release.Set();
                    TreasuryHandler.AfterLimitCheckForTest = null;
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Features.Economy.EconomyConfig.ApplyForTest(prev);
                    TreasuryHandler.ReapPreflightForTest();
                    TreasuryStore.PurgeOwnerForTest(u);
                    Features.Recovery.RecoveryStore.ClearUser(u);
                    KmhEconomyGuard.ResetForTest();
                }
            });

            // A test session's approval lapses at once, so the wait is what proves check and issue are one step.
            Check("Deposit limit: two of one player's approvals are checked and issued one at a time", () =>
            {
                string u = Fresh("dlpair");
                var prev = Pin(100, 100, 10);
                ServerClient c = Client(u);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                int approvals = 0;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) =>
                {
                    if (k == SubProtocol.KmhProtocol.Kind.TreasuryDepositApproval
                        && Newtonsoft.Json.Linq.JObject.FromObject(d)["ok"]?.ToObject<bool>() == true)
                        System.Threading.Interlocked.Increment(ref approvals);
                };
                var reached = new System.Threading.ManualResetEventSlim(false);
                var release = new System.Threading.ManualResetEventSlim(false);
                int calls = 0;
                try
                {
                    Features.Treasury.TreasuryAccess.Grant(u, DateTime.UtcNow.Ticks);
                    TreasuryHandler.AfterPreflightCheckForTest = who =>
                    {
                        if (who != u || System.Threading.Interlocked.Increment(ref calls) != 1) return;
                        reached.Set(); release.Wait(5000);
                    };
                    var first = new System.Threading.Thread(() => TreasuryHandler.PreflightForTest(c, Env(new { req_id = "a", kind = "silver", amount = 80 }))) { IsBackground = true };
                    var second = new System.Threading.Thread(() => TreasuryHandler.PreflightForTest(c, Env(new { req_id = "b", kind = "silver", amount = 80 }))) { IsBackground = true };
                    first.Start();
                    if (!reached.Wait(5000)) return (false, "the first approval never reached the end of its check");
                    second.Start();
                    bool secondWaited = !second.Join(300);
                    release.Set();
                    first.Join(5000); second.Join(5000);
                    bool ok = secondWaited && approvals >= 1;
                    return (ok, $"secondWaitedForTheFirstToIssue={secondWaited} approvals={approvals}");
                }
                finally
                {
                    release.Set();
                    TreasuryHandler.AfterPreflightCheckForTest = null;
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Features.Economy.EconomyConfig.ApplyForTest(prev);
                    TreasuryHandler.ReapPreflightForTest();
                    TreasuryStore.PurgeOwnerForTest(u);
                    KmhEconomyGuard.ResetForTest();
                }
            });

            Check("Deposit limit: past it, a deposit with no approval or carrying more than its approval lands nowhere; an approved one counts", () =>
            {
                string u = Fresh("dlraw");
                string def = "KmhSelftestLim" + Guid.NewGuid().ToString("N").Substring(0, 6);
                Features.ItemLabels.ItemLabelCache.OwnerSetValue(def, 10);
                var prev = Pin(1000, 100, 10);
                ServerClient c = Client(u);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) => { };
                try
                {
                    Features.Treasury.TreasuryAccess.Grant(u, DateTime.UtcNow.Ticks);
                    TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 150, txn_id = "dlraw" + Guid.NewGuid().ToString("N").Substring(0, 8) }));
                    string itemToken = TreasuryHandler.IssuePreflightForTest(c, u, "item", 0, def, 1);
                    TreasuryHandler.DepositItemForTest(c, Env(new { item_def_name = def, qty = 1, deposit_token = itemToken,
                        txn_id = "dlraw" + Guid.NewGuid().ToString("N").Substring(0, 8),
                        payloads = new[] { new { def_name = def, stack_count = 50, scribe_xml = "" } } }));
                    int strayPending = TreasuryStore.UnconfirmedDepositCount(u);
                    int held = Features.Recovery.RecoveryStore.HeldCountFor(u);
                    string silverToken = TreasuryHandler.IssuePreflightForTest(c, u, "silver", 50, "", 0);
                    TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 50, deposit_token = silverToken, txn_id = "dlraw" + Guid.NewGuid().ToString("N").Substring(0, 8) }));
                    int honestPending = TreasuryStore.UnconfirmedDepositCount(u);
                    long counted = KmhEconomyGuard.DepositedLast24h(u);
                    bool ok = strayPending == 0 && held == 0 && honestPending == 1 && counted == 50;
                    return (ok, $"pending after unapproved 150 + swapped 50x stack={strayPending} held={held}; approved 50: pending={honestPending} counted={counted}");
                }
                finally
                {
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Features.Economy.EconomyConfig.ApplyForTest(prev);
                    TreasuryHandler.ReapPreflightForTest();
                    TreasuryStore.PurgeOwnerForTest(u);
                    Features.Recovery.RecoveryStore.ClearUser(u);
                    KmhEconomyGuard.ResetForTest();
                }
            });

            // Every supported client names its deposit; the old immediate credit for one that did not skipped the save hold.
            Check("Deposits: one without a usable transaction id is refused before anything moves; today's clients still book once", () =>
            {
                string u = Fresh("dlname");
                var prev = Pin(100000, 100000, 0);
                ServerClient c = Client(u);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) => { };
                try
                {
                    Features.Treasury.TreasuryAccess.Grant(u, DateTime.UtcNow.Ticks);
                    // Refused before the approval is looked at, so the player's approval is not spent on it.
                    string token = TreasuryHandler.IssuePreflightForTest(c, u, "silver", 40, "", 0);
                    int approvals = TreasuryHandler.OutstandingPreflightForTest;
                    TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 40, deposit_token = token }));
                    bool approvalKept = TreasuryHandler.OutstandingPreflightForTest == approvals;
                    // Where the owner turned the save hold off, a named deposit lands at once: an unnamed one must not.
                    Features.Economy.EconomyConfig noHold = KmhDeepCopy.Of(Features.Economy.EconomyConfig.Current);
                    noHold.Treasury.RequireDurableLocalSave = false;
                    var held = Features.Economy.EconomyConfig.ApplyForTest(noHold);
                    try
                    {
                        TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 40 }));
                        TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 40, txn_id = new string('a', 65) }));
                        TreasuryHandler.DepositItemForTest(c, Env(new { item_def_name = "Steel", qty = 5 }));
                    }
                    finally { Features.Economy.EconomyConfig.ApplyForTest(held); }
                    bool refused = approvalKept && TreasuryStore.GetPersonalSilver(u) == 0 && TreasuryStore.UnconfirmedDepositCount(u) == 0
                                && (TreasuryStore.GetSnapshotFor(u)?.Items?.Count ?? 0) == 0;
                    // The released client's request: a fresh 32-character id. Sent twice (a resend), it is one deposit.
                    string txn = Guid.NewGuid().ToString("N");
                    TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 40, txn_id = txn }));
                    TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 40, txn_id = txn }));
                    int pending = TreasuryStore.UnconfirmedDepositCount(u);
                    bool ok = refused && pending == 1;
                    return (ok, $"unnamed/oversized refused={refused}; a named deposit sent twice is pending once={pending == 1} (pending {pending})");
                }
                finally
                {
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Features.Economy.EconomyConfig.ApplyForTest(prev);
                    TreasuryHandler.ReapPreflightForTest();
                    TreasuryStore.DiscardPendingForTest(u);
                    TreasuryStore.PurgeOwnerForTest(u);
                    KmhEconomyGuard.ResetForTest();
                }
            });

            // An approval means the client already took the goods, so maintenance may delay its deposit but never drop it.
            Check("Deposits: an approved one arriving during maintenance lands once when it ends; any other is still refused", () =>
            {
                string u = Fresh("dlmaint");
                // The new-player limit (10) refuses every unapproved 40, so a landing proves the approval held.
                var prev = Pin(1000, 10, 10);
                ServerClient c = Client(u), other = Client(u);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) => { };
                var enforcement = Features.Enforcement.EnforcementConfig.Current;
                bool hadEnforcement = enforcement.Enabled, gateHeld = false;
                SubProtocol.KmhEnvelope Deposit(string token, string txnId) => SubProtocol.KmhEnvelope.TryParse(new SubProtocol.KmhEnvelope(
                    SubProtocol.KmhProtocol.Kind.TreasuryDepositSilver, new { amount = 40, txn_id = txnId, deposit_token = token }).Serialize());
                try
                {
                    enforcement.Enabled = false;
                    if (!SubProtocol.KmhRouter.IsRegistered(SubProtocol.KmhProtocol.Kind.TreasuryDepositSilver)) TreasuryHandler.Register();
                    SubProtocol.KmhHandshakeHandler.MarkCompatible(c);
                    SubProtocol.KmhHandshakeHandler.MarkCompatible(other);
                    Features.Treasury.TreasuryAccess.Grant(u, DateTime.UtcNow.Ticks);
                    string token = TreasuryHandler.IssuePreflightForTest(c, u, "silver", 40, "", 0);
                    KmhMaintenanceGate.Enter(KmhMaintenanceReason.Backup); gateHeld = true;
                    // Another session naming the approval first must not take its place.
                    SubProtocol.KmhRouter.HandleInbound(other, Deposit(token, Guid.NewGuid().ToString("N")));
                    string txn = Guid.NewGuid().ToString("N");
                    SubProtocol.KmhRouter.HandleInbound(c, Deposit(token, txn));
                    SubProtocol.KmhRouter.HandleInbound(c, Deposit(token, txn));
                    SubProtocol.KmhRouter.HandleInbound(c, Deposit("", Guid.NewGuid().ToString("N")));
                    // Past the late window, and reaped as a dropped session would be: a held deposit outlasts both.
                    TreasuryHandler.AgePreflightForTest(token, TreasuryHandler.LateWindow + TimeSpan.FromMinutes(1));
                    TreasuryHandler.ReapPreflightForTest();
                    int during = TreasuryStore.UnconfirmedDepositCount(u), parked = TreasuryHandler.ParkedDeposits;
                    // A downgrade export now would miss it, and only ending maintenance lets it land.
                    bool exportWaits = (AdminCommands.KmhServerCommands.LegacyExportBlocker(DateTime.UtcNow.Ticks) ?? "").Contains("during maintenance");
                    KmhMaintenanceGate.Release(); gateHeld = false;
                    DateTime until = DateTime.UtcNow.AddSeconds(10);
                    while (TreasuryStore.UnconfirmedDepositCount(u) == 0 && DateTime.UtcNow < until) System.Threading.Thread.Sleep(20);
                    System.Threading.Thread.Sleep(300);
                    int after = TreasuryStore.UnconfirmedDepositCount(u);
                    bool ok = during == 0 && parked == 1 && exportWaits && after == 1 && TreasuryHandler.ParkedDeposits == 0;
                    return (ok, $"pending during maintenance={during}, held={parked}, export waits={exportWaits}, pending after={after}, still held={TreasuryHandler.ParkedDeposits}");
                }
                finally
                {
                    if (gateHeld) KmhMaintenanceGate.Release();
                    enforcement.Enabled = hadEnforcement;
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Features.Economy.EconomyConfig.ApplyForTest(prev);
                    TreasuryHandler.ReapPreflightForTest();
                    TreasuryStore.DiscardPendingForTest(u);
                    TreasuryStore.PurgeOwnerForTest(u);
                    KmhEconomyGuard.ResetForTest();
                }
            });

            // K1: a forced kill loses memory, not the row. Boot lands each hold once, through the same handler, and only
            // after the row was on disk did the player hear it would land.
            Check("Deposits: held through maintenance and then a forced kill, each lands once at the next start (silver and item)", () =>
            {
                string u = Fresh("dlkill");
                var prev = Pin(1000, 10, 10);
                // Without the save hold a landing is a direct credit, which a second boot could not tell from a first.
                var direct = KmhDeepCopy.Of(Features.Economy.EconomyConfig.Current);
                direct.Treasury.RequireDurableLocalSave = false;
                Features.Economy.EconomyConfig.ApplyForTest(direct);
                ServerClient c = Client(u);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                bool toldBeforeRow = false; int told = 0;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) =>
                {
                    if (k != SubProtocol.KmhProtocol.Kind.Notice || !(Newtonsoft.Json.Linq.JObject.FromObject(d)["text"]?.ToString() ?? "").Contains("lands as soon")) return;
                    told++;
                    if (Transactions.KmhTransactionRepository.ForPlayer(u).Count(t => t.TargetKind == Transactions.KmhTransactionRepository.TargetHeldDeposit
                                                                                     && !Transactions.KmhTxStateMachine.IsTerminal(t.State)) < told) toldBeforeRow = true;
                };
                var enforcement = Features.Enforcement.EnforcementConfig.Current;
                bool hadEnforcement = enforcement.Enabled, gateHeld = false;
                try
                {
                    enforcement.Enabled = false;
                    if (!SubProtocol.KmhRouter.IsRegistered(SubProtocol.KmhProtocol.Kind.TreasuryDepositSilver)) TreasuryHandler.Register();
                    SubProtocol.KmhHandshakeHandler.MarkCompatible(c);
                    Features.Treasury.TreasuryAccess.Grant(u, DateTime.UtcNow.Ticks);
                    string silverToken = TreasuryHandler.IssuePreflightForTest(c, u, "silver", 40, "", 0);
                    string itemToken = TreasuryHandler.IssuePreflightForTest(c, u, "item", 0, "Steel", 5);
                    string silverTxn = Guid.NewGuid().ToString("N"), itemTxn = Guid.NewGuid().ToString("N");
                    SubProtocol.KmhEnvelope silver = SubProtocol.KmhEnvelope.TryParse(new SubProtocol.KmhEnvelope(SubProtocol.KmhProtocol.Kind.TreasuryDepositSilver,
                        new { amount = 40, txn_id = silverTxn, deposit_token = silverToken }).Serialize());
                    SubProtocol.KmhEnvelope item = SubProtocol.KmhEnvelope.TryParse(new SubProtocol.KmhEnvelope(SubProtocol.KmhProtocol.Kind.TreasuryDepositItem,
                        new { item_def_name = "Steel", qty = 5, txn_id = itemTxn, deposit_token = itemToken }).Serialize());
                    KmhMaintenanceGate.EnterOwner(); gateHeld = true;
                    SubProtocol.KmhRouter.HandleInbound(c, silver);
                    SubProtocol.KmhRouter.HandleInbound(c, item);
                    SubProtocol.KmhRouter.HandleInbound(c, silver);
                    int held = TreasuryHandler.ParkedDeposits;
                    TreasuryHandler.ForgetHeldForTest();
                    Transactions.KmhTransactionRepository.LoadFromDisk();
                    int OpenFor() => Transactions.KmhTransactionRepository.ForPlayer(u).Count(t => !Transactions.KmhTxStateMachine.IsTerminal(t.State));
                    int rows = OpenFor(), before = TreasuryStore.UnconfirmedDepositCount(u);
                    bool exportWaits = (AdminCommands.KmhServerCommands.LegacyExportBlocker(DateTime.UtcNow.Ticks) ?? "").Contains("from before a crash");
                    KmhMaintenanceGate.ReleaseOwner(); gateHeld = false;
                    Transactions.KmhTransactionRepository.RecoverPendingForTest(u);
                    bool both = TreasuryStore.KnowsTxn(u, silverTxn) && TreasuryStore.KnowsTxn(u, itemTxn);
                    int after = TreasuryStore.UnconfirmedDepositCount(u), open = OpenFor();
                    Transactions.KmhTransactionRepository.LoadFromDisk();
                    Transactions.KmhTransactionRepository.RecoverPendingForTest(u);
                    SubProtocol.KmhRouter.HandleInbound(c, silver);
                    int again = TreasuryStore.UnconfirmedDepositCount(u);
                    bool closed = Transactions.KmhTransactionRepository.ForPlayer(u).TrueForAll(t => t.State == Transactions.KmhTxState.Confirmed && t.Requested == "");
                    bool ok = held == 2 && told == 2 && !toldBeforeRow && rows == 2 && exportWaits && before == 0 && both && after == 2 && open == 0 && again == 2 && closed;
                    return (ok, $"held={held} told={told} toldBeforeRow={toldBeforeRow} rows on disk={rows} export waits={exportWaits} pending before boot={before} landed={both} pending after={after} "
                              + $"rows open={open} after a second boot and a resend={again} rows closed={closed}");
                }
                finally
                {
                    if (gateHeld) KmhMaintenanceGate.ReleaseOwner();
                    TreasuryHandler.ForgetHeldForTest();
                    enforcement.Enabled = hadEnforcement;
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Features.Economy.EconomyConfig.ApplyForTest(prev);
                    TreasuryHandler.ReapPreflightForTest();
                    TreasuryStore.DiscardPendingForTest(u);
                    TreasuryStore.PurgeOwnerForTest(u);
                    KmhEconomyGuard.ResetForTest();
                }
            });

            // Landed, then killed before its row closed: boot finds the deposit already pending and books nothing twice.
            // A freeze in place at boot is still a freeze, and a reset that closed the row stops the drain landing it.
            Check("Deposits: a held deposit is never booked twice, and boot and the drain keep the freeze and reset rules", () =>
            {
                string u = Fresh("dltwice"), f = Fresh("dlfrozen"), r = Fresh("dlreset");
                var prev = Pin(1000, 10, 10);
                ServerClient c = Client(u), cf = Client(f), cr = Client(r);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) => { };
                var enforcement = Features.Enforcement.EnforcementConfig.Current;
                bool hadEnforcement = enforcement.Enabled, gateHeld = false;
                SubProtocol.KmhEnvelope Silver(string token, string txn) => SubProtocol.KmhEnvelope.TryParse(new SubProtocol.KmhEnvelope(
                    SubProtocol.KmhProtocol.Kind.TreasuryDepositSilver, new { amount = 40, txn_id = txn, deposit_token = token }).Serialize());
                try
                {
                    enforcement.Enabled = false;
                    if (!SubProtocol.KmhRouter.IsRegistered(SubProtocol.KmhProtocol.Kind.TreasuryDepositSilver)) TreasuryHandler.Register();
                    foreach (ServerClient x in new[] { c, cf, cr }) SubProtocol.KmhHandshakeHandler.MarkCompatible(x);
                    foreach (string x in new[] { u, f, r }) Features.Treasury.TreasuryAccess.Grant(x, DateTime.UtcNow.Ticks);
                    KmhMaintenanceGate.EnterOwner(); gateHeld = true;
                    // A reset closes r's row while it is held, so the stop's landing skips it.
                    string rToken = TreasuryHandler.IssuePreflightForTest(cr, r, "silver", 40, "", 0);
                    SubProtocol.KmhRouter.HandleInbound(cr, Silver(rToken, Guid.NewGuid().ToString("N")));
                    Transactions.KmhTransactionRepository.AbortAllFor(r);
                    TreasuryHandler.LandHeld();
                    int resetLanded = TreasuryStore.UnconfirmedDepositCount(r);
                    bool rClosed = Transactions.KmhTransactionRepository.ForPlayer(r).TrueForAll(t => Transactions.KmhTxStateMachine.IsTerminal(t.State));

                    string token = TreasuryHandler.IssuePreflightForTest(c, u, "silver", 40, "", 0), fToken = TreasuryHandler.IssuePreflightForTest(cf, f, "silver", 40, "", 0);
                    string txn = Guid.NewGuid().ToString("N");
                    SubProtocol.KmhRouter.HandleInbound(c, Silver(token, txn));
                    SubProtocol.KmhRouter.HandleInbound(cf, Silver(fToken, Guid.NewGuid().ToString("N")));
                    // u's landing ran (as the drain's would), then the kill came before its row was closed.
                    TreasuryHandler.DepositSilverForTest(c, Silver(token, txn));
                    int landed = TreasuryStore.UnconfirmedDepositCount(u);
                    TreasuryHandler.ForgetHeldForTest();
                    Transactions.KmhTransactionRepository.LoadFromDisk();
                    KmhMaintenanceGate.ReleaseOwner(); gateHeld = false;
                    // u is frozen too: a deposit that already landed is closed as landed, never refused.
                    KmhEconomyGuard.Freeze(f, "selftest", "selftest", out _);
                    KmhEconomyGuard.Freeze(u, "selftest", "selftest", out _);
                    Transactions.KmhTransactionRepository.RecoverPendingForTest(u);
                    Transactions.KmhTransactionRepository.RecoverPendingForTest(f);
                    int once = TreasuryStore.UnconfirmedDepositCount(u), frozenLanded = TreasuryStore.UnconfirmedDepositCount(f);
                    bool uClosed = Transactions.KmhTransactionRepository.ForPlayer(u).TrueForAll(t => t.State == Transactions.KmhTxState.Confirmed);
                    bool fClosed = Transactions.KmhTransactionRepository.ForPlayer(f).TrueForAll(t => t.State == Transactions.KmhTxState.Rejected);
                    bool ok = landed == 1 && once == 1 && uClosed && frozenLanded == 0 && fClosed && resetLanded == 0 && rClosed;
                    return (ok, $"landed before the kill={landed} pending after boot={once} row closed={uClosed} | frozen at boot: landed={frozenLanded} "
                              + $"row refused={fClosed} | reset while held: landed={resetLanded} row closed={rClosed}");
                }
                finally
                {
                    if (gateHeld) KmhMaintenanceGate.ReleaseOwner();
                    TreasuryHandler.ForgetHeldForTest();
                    enforcement.Enabled = hadEnforcement;
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Features.Economy.EconomyConfig.ApplyForTest(prev);
                    TreasuryHandler.ReapPreflightForTest();
                    foreach (string x in new[] { u, f, r }) { TreasuryStore.DiscardPendingForTest(x); TreasuryStore.PurgeOwnerForTest(x); }
                    KmhEconomyGuard.Unfreeze(f, out _);
                    KmhEconomyGuard.Unfreeze(u, out _);
                    KmhEconomyGuard.ResetForTest();
                }
            });

            // A boot whose treasury write fails must not close the row as refused: the goods are still owed.
            Check("Deposits: a held deposit whose landing cannot be written at boot stays open and lands at the next start", () =>
            {
                string u = Fresh("dldisk");
                var prev = Pin(1000, 10, 10);
                ServerClient c = Client(u);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) => { };
                var enforcement = Features.Enforcement.EnforcementConfig.Current;
                bool hadEnforcement = enforcement.Enabled, gateHeld = false;
                try
                {
                    enforcement.Enabled = false;
                    if (!SubProtocol.KmhRouter.IsRegistered(SubProtocol.KmhProtocol.Kind.TreasuryDepositSilver)) TreasuryHandler.Register();
                    SubProtocol.KmhHandshakeHandler.MarkCompatible(c);
                    Features.Treasury.TreasuryAccess.Grant(u, DateTime.UtcNow.Ticks);
                    string token = TreasuryHandler.IssuePreflightForTest(c, u, "silver", 40, "", 0), txn = Guid.NewGuid().ToString("N");
                    KmhMaintenanceGate.EnterOwner(); gateHeld = true;
                    SubProtocol.KmhRouter.HandleInbound(c, SubProtocol.KmhEnvelope.TryParse(new SubProtocol.KmhEnvelope(
                        SubProtocol.KmhProtocol.Kind.TreasuryDepositSilver, new { amount = 40, txn_id = txn, deposit_token = token }).Serialize()));
                    TreasuryHandler.ForgetHeldForTest();
                    Transactions.KmhTransactionRepository.LoadFromDisk();
                    KmhMaintenanceGate.ReleaseOwner(); gateHeld = false;
                    string treasury = System.IO.Path.GetFullPath(KmhDataPaths.TreasuryDir);
                    int duringFailure;
                    bool openAfterFailure;
                    using (JsonFileStore.FailWritesForTest(p => System.IO.Path.GetFullPath(p).StartsWith(treasury, StringComparison.OrdinalIgnoreCase) ? "injected: disk full" : null))
                    {
                        Transactions.KmhTransactionRepository.RecoverPendingForTest(u);
                        duringFailure = TreasuryStore.UnconfirmedDepositCount(u);
                        openAfterFailure = Transactions.KmhTransactionRepository.ForPlayer(u).Exists(t => !Transactions.KmhTxStateMachine.IsTerminal(t.State));
                    }
                    // The next start: a new process, reading the rows from disk.
                    TreasuryHandler.ForgetHeldForTest();
                    Transactions.KmhTransactionRepository.LoadFromDisk();
                    Transactions.KmhTransactionRepository.RecoverPendingForTest(u);
                    int landed = TreasuryStore.UnconfirmedDepositCount(u);
                    bool closed = Transactions.KmhTransactionRepository.ForPlayer(u).TrueForAll(t => t.State == Transactions.KmhTxState.Confirmed);
                    bool ok = duringFailure == 0 && openAfterFailure && landed == 1 && TreasuryStore.KnowsTxn(u, txn) && closed;
                    return (ok, $"pending while writes fail={duringFailure} row still open={openAfterFailure} pending at the next start={landed} row closed={closed}");
                }
                finally
                {
                    if (gateHeld) KmhMaintenanceGate.ReleaseOwner();
                    TreasuryHandler.ForgetHeldForTest();
                    JsonFileStore.ClearFailureStateForTest();
                    enforcement.Enabled = hadEnforcement;
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Features.Economy.EconomyConfig.ApplyForTest(prev);
                    TreasuryHandler.ReapPreflightForTest();
                    TreasuryStore.DiscardPendingForTest(u);
                    TreasuryStore.PurgeOwnerForTest(u);
                    KmhEconomyGuard.ResetForTest();
                }
            });

            // I-137: approved goods already left the colony, so a vault write failing on arrival must hold the deposit, not drop it.
            Check("Deposits: an approved deposit whose vault write fails is held and lands once at the next start", () =>
            {
                string u = Fresh("dlunrec");
                var prev = Pin(1000, 10, 10);
                ServerClient c = Client(u);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                int told = 0;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) =>
                {
                    if (k == SubProtocol.KmhProtocol.Kind.Notice && (Newtonsoft.Json.Linq.JObject.FromObject(d)["text"]?.ToString() ?? "").Contains("kept safe")) told++;
                };
                var enforcement = Features.Enforcement.EnforcementConfig.Current;
                bool hadEnforcement = enforcement.Enabled;
                try
                {
                    enforcement.Enabled = false;
                    if (!SubProtocol.KmhRouter.IsRegistered(SubProtocol.KmhProtocol.Kind.TreasuryDepositSilver)) TreasuryHandler.Register();
                    SubProtocol.KmhHandshakeHandler.MarkCompatible(c);
                    Features.Treasury.TreasuryAccess.Grant(u, DateTime.UtcNow.Ticks);
                    string token = TreasuryHandler.IssuePreflightForTest(c, u, "silver", 40, "", 0), txn = Guid.NewGuid().ToString("N");
                    SubProtocol.KmhEnvelope deposit = SubProtocol.KmhEnvelope.TryParse(new SubProtocol.KmhEnvelope(
                        SubProtocol.KmhProtocol.Kind.TreasuryDepositSilver, new { amount = 40, txn_id = txn, deposit_token = token }).Serialize());
                    string treasury = System.IO.Path.GetFullPath(KmhDataPaths.TreasuryDir);
                    int pendingDuring;
                    bool rowOpen;
                    using (JsonFileStore.FailWritesForTest(p => System.IO.Path.GetFullPath(p).StartsWith(treasury, StringComparison.OrdinalIgnoreCase) ? "injected: disk full" : null))
                    {
                        SubProtocol.KmhRouter.HandleInbound(c, deposit);
                        pendingDuring = TreasuryStore.UnconfirmedDepositCount(u);
                        rowOpen = Transactions.KmhTransactionRepository.ForPlayer(u).Exists(t => t.TargetKind == Transactions.KmhTransactionRepository.TargetHeldDeposit
                                                                                               && !Transactions.KmhTxStateMachine.IsTerminal(t.State));
                    }
                    JsonFileStore.ClearFailureStateForTest();
                    TreasuryHandler.ForgetHeldForTest();
                    Transactions.KmhTransactionRepository.LoadFromDisk();
                    Transactions.KmhTransactionRepository.RecoverPendingForTest(u);
                    Transactions.KmhTransactionRepository.LoadFromDisk();
                    Transactions.KmhTransactionRepository.RecoverPendingForTest(u);
                    int landed = TreasuryStore.UnconfirmedDepositCount(u);
                    bool closed = Transactions.KmhTransactionRepository.ForPlayer(u).TrueForAll(t => t.State == Transactions.KmhTxState.Confirmed);
                    bool ok = pendingDuring == 0 && rowOpen && told == 1 && landed == 1 && TreasuryStore.KnowsTxn(u, txn) && closed;
                    return (ok, $"pending while writes fail={pendingDuring} held row={rowOpen} told={told} pending after two starts={landed} row closed={closed}");
                }
                finally
                {
                    TreasuryHandler.ForgetHeldForTest();
                    JsonFileStore.ClearFailureStateForTest();
                    enforcement.Enabled = hadEnforcement;
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Features.Economy.EconomyConfig.ApplyForTest(prev);
                    TreasuryHandler.ReapPreflightForTest();
                    TreasuryStore.DiscardPendingForTest(u);
                    TreasuryStore.PurgeOwnerForTest(u);
                    KmhEconomyGuard.ResetForTest();
                }
            });

            // A stop never ends maintenance: what it holds must land before the stores are written, or it is lost silently.
            Check("Deposits: one held through maintenance lands when the server stops, before its final save", () =>
            {
                string u = Fresh("dlstop");
                var prev = Pin(1000, 10, 10);
                // With the save hold off too: a landing that may run again after a crash is always a pending deposit.
                var direct = KmhDeepCopy.Of(Features.Economy.EconomyConfig.Current);
                direct.Treasury.RequireDurableLocalSave = false;
                Features.Economy.EconomyConfig.ApplyForTest(direct);
                ServerClient c = Client(u);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) => { };
                var enforcement = Features.Enforcement.EnforcementConfig.Current;
                bool hadEnforcement = enforcement.Enabled;
                try
                {
                    enforcement.Enabled = false;
                    if (!SubProtocol.KmhRouter.IsRegistered(SubProtocol.KmhProtocol.Kind.TreasuryDepositSilver)) TreasuryHandler.Register();
                    SubProtocol.KmhHandshakeHandler.MarkCompatible(c);
                    Features.Treasury.TreasuryAccess.Grant(u, DateTime.UtcNow.Ticks);
                    string token = TreasuryHandler.IssuePreflightForTest(c, u, "silver", 40, "", 0);
                    KmhMaintenanceGate.EnterOwner();
                    SubProtocol.KmhRouter.HandleInbound(c, SubProtocol.KmhEnvelope.TryParse(new SubProtocol.KmhEnvelope(
                        SubProtocol.KmhProtocol.Kind.TreasuryDepositSilver, new { amount = 40, txn_id = Guid.NewGuid().ToString("N"), deposit_token = token }).Serialize()));
                    int held = TreasuryHandler.ParkedDeposits;
                    TreasuryHandler.LandHeld();
                    int pending = TreasuryStore.UnconfirmedDepositCount(u);
                    string stop = ReadSource("Maintenance/KmhShutdown.cs") ?? "";
                    int gate = stop.IndexOf("Enter(KmhMaintenanceReason.Shutdown)", StringComparison.Ordinal);
                    int land = gate < 0 ? -1 : stop.IndexOf("TreasuryHandler.LandHeld()", gate, StringComparison.Ordinal);
                    bool beforeSave = land > gate && stop.IndexOf("KmhDataFlush.FlushAll()", Math.Max(land, 0), StringComparison.Ordinal) > land;
                    // Its row closes with the landing, or the next boot would try it again.
                    bool rowClosed = Transactions.KmhTransactionRepository.ForPlayer(u).Count > 0
                                  && Transactions.KmhTransactionRepository.ForPlayer(u).TrueForAll(t => t.State == Transactions.KmhTxState.Confirmed);
                    bool ok = held == 1 && pending == 1 && rowClosed && TreasuryHandler.ParkedDeposits == 0 && KmhMaintenanceGate.IsActive && beforeSave;
                    return (ok, $"held={held}, pending after landing={pending}, row closed={rowClosed}, still held={TreasuryHandler.ParkedDeposits}, gate still closed={KmhMaintenanceGate.IsActive}, stop lands before its save={beforeSave}");
                }
                finally
                {
                    KmhMaintenanceGate.ReleaseOwner();
                    enforcement.Enabled = hadEnforcement;
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Features.Economy.EconomyConfig.ApplyForTest(prev);
                    TreasuryHandler.ReapPreflightForTest();
                    TreasuryStore.DiscardPendingForTest(u);
                    TreasuryStore.PurgeOwnerForTest(u);
                    KmhEconomyGuard.ResetForTest();
                }
            });

            // DM-D4: the new-player limit (10) refuses every unapproved 50, so a late deposit landing proves the late window.
            Check("Deposit approval: a late but exact deposit on the approving session completes once; replays, other sessions, other amounts and stale approvals do not", () =>
            {
                string u = Fresh("dlate");
                var prev = Pin(1000, 10, 10);
                ServerClient c = Client(u), other = Client(u);
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                var said = new List<string>();
                SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) => said.Add(Newtonsoft.Json.JsonConvert.SerializeObject(d));
                string Txn() => "dlate" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string Late(long amount, TimeSpan age)
                {
                    string t = TreasuryHandler.IssuePreflightForTest(c, u, "silver", amount, "", 0);
                    TreasuryHandler.AgePreflightForTest(t, age);
                    return t;
                }
                int Pending() => TreasuryStore.UnconfirmedDepositCount(u);
                try
                {
                    Features.Treasury.TreasuryAccess.Grant(u, DateTime.UtcNow.Ticks);
                    TimeSpan oneMinute = TimeSpan.FromMinutes(1);

                    string token = Late(50, oneMinute);
                    long reserved = TreasuryHandler.ReservedValueForTest(u);
                    string txn = Txn();
                    TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 50, deposit_token = token, txn_id = txn }));
                    bool late = Pending() == 1;
                    said.Clear();
                    TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 50, deposit_token = token, txn_id = txn }));
                    bool sameIsQuiet = !said.Exists(s => s.Contains("already used"));
                    TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 50, deposit_token = token, txn_id = Txn() }));
                    // Named as a replay, not merely caught by the limit that happens to apply to this account.
                    bool once = Pending() == 1 && sameIsQuiet && said.Exists(s => s.Contains("already used"));

                    string foreign = Late(50, oneMinute);
                    TreasuryHandler.DepositSilverForTest(other, Env(new { amount = 50, deposit_token = foreign, txn_id = Txn() }));
                    string wrong = Late(50, oneMinute);
                    TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 60, deposit_token = wrong, txn_id = Txn() }));
                    string stale = Late(50, TreasuryHandler.LateWindow + oneMinute);
                    TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 50, deposit_token = stale, txn_id = Txn() }));
                    bool refused = Pending() == 1;
                    // A refused attempt leaves the approval for its own deposit: the foreign one still completes for its owner.
                    TreasuryHandler.DepositSilverForTest(c, Env(new { amount = 50, deposit_token = foreign, txn_id = Txn() }));
                    bool kept = Pending() == 2;

                    // Open approvals are capped, before any limit is asked.
                    for (int i = 0; i < TreasuryHandler.MaxOpenApprovals; i++) TreasuryHandler.IssuePreflightForTest(c, u, "silver", 1, "", 0);
                    bool capped = !TreasuryHandler.SilverPreflightForTest(u, 1, out string capWhy) && (capWhy ?? "").Contains("Several approved");

                    bool ok = reserved == 50 && late && once && refused && kept && capped;
                    return (ok, $"reservedWhileLate={reserved} lateCompleted={late} onceOnly={once} othersRefused={refused} foreignAttemptBurnedNothing={kept} capped={capped} ({capWhy})");
                }
                finally
                {
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Features.Economy.EconomyConfig.ApplyForTest(prev);
                    TreasuryHandler.ReapPreflightForTest();
                    TreasuryStore.PurgeOwnerForTest(u);
                    KmhEconomyGuard.ResetForTest();
                }
            });

            Check("Anti-cheat alerts: one per account per half hour, and none at all with AlertStaff off", () =>
            {
                var alerts = new List<string>();
                var prev = Pin(1000, 100, 10);
                KmhEconomyGuard.ResetAlertsForTest();
                KmhEconomyGuard.AlertForTest = alerts.Add;
                try
                {
                    Features.Economy.EconomyConfig.Current.AntiCheat.AlertStaff = false;
                    KmhEconomyGuard.AlertStaff("selftest-off", "off");
                    Features.Economy.EconomyConfig.Current.AntiCheat.AlertStaff = true;
                    KmhEconomyGuard.AlertStaff("selftest-a", "a1");
                    KmhEconomyGuard.AlertStaff("selftest-a", "a2");
                    KmhEconomyGuard.AlertStaff("selftest-b", "b1");
                    bool ok = alerts.SequenceEqual(new[] { "a1", "b1" });
                    return (ok, "posted: " + string.Join(", ", alerts));
                }
                finally { KmhEconomyGuard.AlertForTest = null; KmhEconomyGuard.ResetAlertsForTest(); Features.Economy.EconomyConfig.ApplyForTest(prev); }
            });

            Check("Freeze: a frozen account's deposits, trades and transfers stop at the router, while chat, reports and reads pass", () =>
            {
                string u = Fresh("frz");
                ServerClient c = Client(u);
                SubProtocol.KmhHandshakeHandler.MarkCompatible(c);
                var notices = new List<string>();
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                bool hadEnforcement = Features.Enforcement.EnforcementConfig.Current.Enabled;
                try
                {
                    Features.Enforcement.EnforcementConfig.Current.Enabled = false;
                    if (!SubProtocol.KmhRouter.IsRegistered(SubProtocol.KmhProtocol.Kind.TreasuryDepositPreflight)) TreasuryHandler.Register();
                    SubProtocol.KmhRouter.OutboundForTest = (cl, k, d) =>
                    {
                        if (cl == c && k == SubProtocol.KmhProtocol.Kind.Notice)
                            notices.Add(Newtonsoft.Json.Linq.JObject.FromObject(d)["text"]?.ToString() ?? "");
                    };
                    KmhEconomyGuard.Freeze(u, "selftest", "selftest", out _);
                    SubProtocol.KmhRouter.HandleInbound(c, SubProtocol.KmhEnvelope.TryParse(new SubProtocol.KmhEnvelope(
                        SubProtocol.KmhProtocol.Kind.TreasuryDepositPreflight, new { req_id = "frz", kind = "silver", amount = 10 }).Serialize()));
                    bool routerRefused = notices.Contains(KmhEconomyGuard.FrozenRefusal);
                    string[] blocked =
                    {
                        SubProtocol.KmhProtocol.Kind.TreasuryOpen, SubProtocol.KmhProtocol.Kind.TreasuryDepositSilver,
                        SubProtocol.KmhProtocol.Kind.TreasuryWithdrawSilver, SubProtocol.KmhProtocol.Kind.MarketplaceBuy,
                        SubProtocol.KmhProtocol.Kind.MarketplacePost, SubProtocol.KmhProtocol.Kind.AuctionBid,
                        SubProtocol.KmhProtocol.Kind.GuildDonate, SubProtocol.KmhProtocol.Kind.GuildWithdraw,
                        SubProtocol.KmhProtocol.Kind.MailSend, SubProtocol.KmhProtocol.Kind.WorldDeliver,
                        SubProtocol.KmhProtocol.Kind.WantFulfill, SubProtocol.KmhProtocol.Kind.SiteBuild,
                        SubProtocol.KmhProtocol.Kind.QuestPost, SubProtocol.KmhProtocol.Kind.ConnectedDeposit,
                    };
                    string[] open =
                    {
                        SubProtocol.KmhProtocol.Kind.ChatSend, SubProtocol.KmhProtocol.Kind.ReportSubmit,
                        SubProtocol.KmhProtocol.Kind.TreasuryRequest, SubProtocol.KmhProtocol.Kind.ColonyReport,
                        SubProtocol.KmhProtocol.Kind.EnforcementProfileRequest, SubProtocol.KmhProtocol.Kind.GuildLeave,
                        SubProtocol.KmhProtocol.Kind.Hello, SubProtocol.KmhProtocol.Kind.Ping,
                        SubProtocol.KmhProtocol.Kind.TreasuryDepositConfirm, SubProtocol.KmhProtocol.Kind.TreasuryDepositReconcile,
                    };
                    var leak = blocked.Where(k => KmhEconomyGuard.RefusalFor(u, k) == null).ToList();
                    var shut = open.Where(k => KmhEconomyGuard.RefusalFor(u, k) != null).ToList();
                    KmhEconomyGuard.Unfreeze(u, out _);
                    bool thawed = blocked.All(k => KmhEconomyGuard.RefusalFor(u, k) == null);
                    bool ok = routerRefused && leak.Count == 0 && shut.Count == 0 && thawed;
                    return (ok, $"routerRefused={routerRefused} [{string.Join(" | ", notices)}] stillOpen=[{string.Join(",", leak)}] "
                              + $"wronglyShut=[{string.Join(",", shut)}] allOpenAfterUnfreeze={thawed}");
                }
                finally
                {
                    SubProtocol.KmhRouter.OutboundForTest = hadOut;
                    Features.Enforcement.EnforcementConfig.Current.Enabled = hadEnforcement;
                    KmhEconomyGuard.ResetForTest();
                }
            });

            Check("Freeze: a frozen account is off the boards, and its listings and auctions cannot be bought until it is lifted", () =>
            {
                string seller = Fresh("frzs"), buyer = Fresh("frzb");
                try
                {
                    if (!TreasuryStore.DepositItem(seller, "Steel", 20, "selftest seed") || !TreasuryStore.DepositSilver(buyer, 50_000, "selftest seed"))
                        return (false, "seed deposits refused");
                    long listing = Features.Marketplace.MarketplaceStore.Post(seller, "Steel", 10, 10, "public", 0, out string postWhy);
                    (long auction, string auctionWhy) = Features.Auctions.AuctionStore.Post(seller, "Steel", "", 0, 10, 100, 0, 0, 1, "public");
                    if (listing == 0 || auction == 0) return (false, $"seed: listing {postWhy} / auction {auctionWhy}");
                    KmhEconomyGuard.Freeze(seller, "selftest", "selftest", out _);
                    bool hidden = Features.Leaderboards.LeaderboardEngine.BannedNow()(seller) && Features.Leaderboards.LeaderboardEngine.HiddenNow()(seller);
                    bool boughtFrozen = Features.Marketplace.MarketplaceStore.Buy(buyer, listing, 1, out _, out _, out _);
                    var bidFrozen = Features.Auctions.AuctionStore.Bid(buyer, auction, 100);
                    KmhEconomyGuard.Unfreeze(seller, out _);
                    bool listedAgain = !Features.Leaderboards.LeaderboardEngine.BannedNow()(seller);
                    bool boughtThawed = Features.Marketplace.MarketplaceStore.Buy(buyer, listing, 1, out _, out _, out _);
                    bool ok = hidden && !boughtFrozen && !bidFrozen.Ok && listedAgain && boughtThawed;
                    return (ok, $"hidden={hidden} boughtWhileFrozen={boughtFrozen} bidWhileFrozen={bidFrozen.Ok} ({bidFrozen.Reason}) "
                              + $"onBoardsAfter={listedAgain} boughtAfter={boughtThawed}");
                }
                finally
                {
                    KmhEconomyGuard.ResetForTest();
                    Features.Marketplace.MarketplaceStore.PurgeSeller(seller);
                    Features.Auctions.AuctionStore.PurgeUser(seller);
                    Transactions.KmhTransactionRepository.AbortAllFor(buyer);
                    Features.Delivery.DeliveryStore.PurgeUser(buyer);
                    TreasuryStore.PurgeOwnerForTest(seller);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                }
            });

            Check("Freeze: a frozen account's wants, quest bounties and auctions pay nobody until it is lifted", () =>
            {
                string poster = Fresh("frzw"), alt = Fresh("frza");
                long auction = 0;
                try
                {
                    if (!TreasuryStore.DepositSilver(poster, 50_000, "selftest seed") || !TreasuryStore.DepositItem(alt, "Steel", 20, "selftest seed")
                        || !TreasuryStore.DepositItem(poster, "Steel", 10, "selftest seed") || !TreasuryStore.DepositSilver(alt, 5_000, "selftest seed"))
                        return (false, "seed deposits refused");
                    (long want, string wantWhy) = Features.WantBoard.WantStore.Post(poster, "Steel", 5, 100, 1, "public", 0, "");
                    (long posted, string auctionWhy) = Features.Auctions.AuctionStore.Post(poster, "Steel", "", 0, 10, 100, 0, 0, 1, "public");
                    auction = posted;
                    if (want == 0 || auction == 0) return (false, $"seed: want {wantWhy} / auction {auctionWhy}");
                    if (!Features.Auctions.AuctionStore.Bid(alt, auction, 400).Ok) return (false, "seed bid refused");
                    long quest = Features.Quests.QuestStore.Post(poster, Features.Quests.Dto.QuestEntry.KindDeliverItem, "public",
                        "selftest freeze", "Bring steel for the selftest please", 10, "Steel", 1, 24);
                    if (quest == 0) return (false, "seed quest refused");
                    KmhEconomyGuard.Freeze(poster, "selftest", "selftest", out _);
                    var fill = Features.WantBoard.WantStore.Fulfill(alt, want, 5);
                    Features.Auctions.AuctionStore.SettleNow(auction);
                    bool auctionHeld = Features.Auctions.AuctionStore.Exists(auction);
                    bool questHeld = !Features.Quests.QuestStore.Claim(alt, quest);
                    bool questsWired = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Quests.QuestStore", "Claim").Contains("PosterFrozen")
                                    && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Quests.QuestStore", "Submit").Contains("PosterFrozen")
                                    && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Quests.QuestStore", "VerifyComplete").Contains("PosterFrozen");
                    bool ok = !fill.Ok && auctionHeld && questHeld && questsWired;
                    return (ok, $"wantFilled={fill.Ok} ('{fill.Reason}') auctionHeld={auctionHeld} questClaimRefused={questHeld} questGates={questsWired}");
                }
                finally
                {
                    KmhEconomyGuard.ResetForTest();
                    if (auction != 0 && Features.Auctions.AuctionStore.Exists(auction)) Features.Auctions.AuctionStore.Cancel(poster, auction);
                    Features.Quests.QuestStore.PurgePoster(poster);
                    Features.WantBoard.WantStore.PurgeBuyer(poster);
                    Features.Auctions.AuctionStore.PurgeUser(poster);
                    Transactions.KmhTransactionRepository.AbortAllFor(alt);
                    Transactions.KmhTransactionRepository.AbortAllFor(poster);
                    TreasuryStore.PurgeOwnerForTest(poster);
                    TreasuryStore.PurgeOwnerForTest(alt);
                }
            });

            Check("Freeze: mail a frozen account sent before the freeze cannot be accepted until it is lifted", () =>
            {
                string sender = Fresh("frzm"), alt = Fresh("frza");
                try
                {
                    if (!TreasuryStore.DepositSilver(sender, 5_000, "selftest seed")) return (false, "seed deposit refused");
                    long id = Features.Mail.MailStore.Send(sender, alt, "s", "b", 1_000, null, null, out _, out _, out string sendWhy);
                    if (id == 0) return (false, "send: " + sendWhy);
                    KmhEconomyGuard.Freeze(sender, "selftest", "selftest", out _);
                    bool claimedFrozen = Features.Mail.MailStore.Claim(alt, id, out _, out _, out string why);
                    long altWhileFrozen = TreasuryStore.GetPersonalSilver(alt);
                    KmhEconomyGuard.Unfreeze(sender, out _);
                    bool claimedThawed = Features.Mail.MailStore.Claim(alt, id, out _, out _, out _);
                    bool ok = !claimedFrozen && altWhileFrozen == 0 && claimedThawed && TreasuryStore.GetPersonalSilver(alt) == 1_000;
                    return (ok, $"claimed while frozen={claimedFrozen} ({why}) alt silver then={altWhileFrozen}; claimed after={claimedThawed}");
                }
                finally
                {
                    KmhEconomyGuard.ResetForTest();
                    Features.Mail.MailStore.PurgeUser(alt);
                    Features.Mail.MailStore.PurgeUser(sender);
                    TreasuryStore.PurgeOwnerForTest(sender);
                    TreasuryStore.PurgeOwnerForTest(alt);
                }
            });

            Check("Freeze: a guild withdraw typed in chat, and a Discord trade, are refused for a frozen account", () =>
            {
                var handle = typeof(Features.Guilds.Patches.Patch_PM_Chat_GuildCommands).GetMethod("HandleCommand",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                if (handle == null) return (false, "HandleCommand not found");
                string owner = Fresh("frzg");
                string guild = "Frozengate " + Guid.NewGuid().ToString("N").Substring(0, 6);
                ulong id = 0x0500_0000_0000_0000UL | (ulong)(DateTime.UtcNow.Ticks & 0xFFFF_FFFF);
                var msg = new Features.Discord.KmhDiscordMessage { Author = new Features.Discord.KmhDiscordUser { Id = id } };
                ServerClient client = Client(owner);
                bool hadEnforcement = Features.Enforcement.EnforcementConfig.Current.Enabled;
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(owner, guild, out string why)) return (false, "seed: " + why);
                    TreasuryStore.DepositGuildSilverOnce(guild, "selftest-seed-" + Guid.NewGuid().ToString("N"), 1000, owner, "selftest seed");
                    Features.LinkedAccounts.LinkedAccountsStore.SetLink(owner, "d_" + owner, id, out _);
                    SubProtocol.KmhHandshakeHandler.MarkCompatible(client);
                    Features.Enforcement.EnforcementConfig.Current.Enabled = false;
                    KmhEconomyGuard.Freeze(owner, "selftest", "selftest", out _);
                    handle.Invoke(null, new object[] { client, "/kmh guild withdraw 100" });
                    long frozenVault = TreasuryStore.GetGuildSilver(guild);
                    string frozenTrader = Features.Discord.DiscordCommandUtil.ActiveLinkedUser(msg, Features.LinkedAccounts.DiscordIdentity.Economy, "to trade", out string tradeWhy);
                    KmhEconomyGuard.Unfreeze(owner, out _);
                    handle.Invoke(null, new object[] { client, "/kmh guild withdraw 100" });
                    long thawedVault = TreasuryStore.GetGuildSilver(guild);
                    string thawedTrader = Features.Discord.DiscordCommandUtil.ActiveLinkedUser(msg, Features.LinkedAccounts.DiscordIdentity.Economy, "to trade", out _);
                    bool ok = frozenVault == 1000 && frozenTrader == null && tradeWhy == KmhEconomyGuard.FrozenRefusal
                           && thawedVault == 900 && thawedTrader == owner;
                    return (ok, $"chat withdraw while frozen left {frozenVault}, after {thawedVault}; Discord trade while frozen="
                              + $"{frozenTrader ?? "(refused)"} after={thawedTrader ?? "(refused)"}");
                }
                finally
                {
                    Features.Enforcement.EnforcementConfig.Current.Enabled = hadEnforcement;
                    KmhEconomyGuard.ResetForTest();
                    Features.LinkedAccounts.LinkedAccountsStore.Unlink(owner);
                    Transactions.KmhTransactionRepository.AbortAllFor(owner);
                    Features.Delivery.DeliveryStore.PurgeUser(owner);
                    GuildStore.Leave(owner, out _);
                    TreasuryStore.PurgeOwnerForTest(owner);
                    TreasuryStore.PurgeOwnerForTest(guild);
                }
            });

            Check("Guild ranks: a plain member is refused every Admin action the Owner may take", () =>
            {
                string owner = Fresh("gro"), member = Fresh("grm");
                string guild = "Ranks " + Guid.NewGuid().ToString("N").Substring(0, 6);
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(owner, guild, out string why)) return (false, "seed: " + why);
                    if (!GuildStore.SetOpenJoin(owner, true, out why) || !GuildStore.JoinGuild(member, guild, out why)) return (false, "join: " + why);
                    // Each refusal must be the rank's: one for another reason would hide a missing gate.
                    var wrong = new List<string>();
                    void ByRank(string what, bool done, string reason)
                    {
                        if (done || (reason ?? "").IndexOf("admin", StringComparison.OrdinalIgnoreCase) < 0) wrong.Add($"{what}: {(done ? "ALLOWED" : reason)}");
                    }
                    ByRank("motd", GuildStore.SetMotd(member, "member motd", out string r1), r1);
                    ByRank("open-join", GuildStore.SetOpenJoin(member, false, out string r2), r2);
                    var hall = GuildStore.SetGuildHall(member, 7); ByRank("hall", hall.ok, hall.reason);
                    var unhall = GuildStore.RemoveGuildHall(member); ByRank("hall-remove", unhall.ok, unhall.reason);
                    ByRank("perk", GuildStore.BuyPerk(member, "site_max_workers", out string r5, out _, out _), r5);
                    ByRank("settings", GuildStore.SaveSettings(member, new Features.Guilds.Dto.GuildSettingsDto(), out string r6), r6);
                    bool ownerMay = GuildStore.SetMotd(owner, "owner motd") && GuildStore.SetGuildHall(owner, 7).ok;
                    // Raised to Admin, they still act only on lower ranks: the Owner is out of reach.
                    for (int i = 0; i < 3; i++) GuildStore.Promote(owner, member, out _);
                    bool reachedAdmin = GuildStore.RankOf(member) == Features.Guilds.Dto.GuildMemberDto.RankAdmin;
                    bool ownerSafe = !GuildStore.Demote(member, owner, out string dr) && (dr ?? "").Contains("ranked below you")
                                  && GuildStore.RankOf(owner) == Features.Guilds.Dto.GuildMemberDto.RankOwner;
                    bool ok = wrong.Count == 0 && ownerMay && reachedAdmin && ownerSafe;
                    return (ok, wrong.Count == 0 ? $"member refused by rank on all six; owner allowed={ownerMay}; admin cannot demote the owner={ownerSafe} (admin reached={reachedAdmin})"
                                                 : string.Join("; ", wrong));
                }
                finally
                {
                    GuildStore.Leave(member, out _);
                    GuildStore.Leave(owner, out _);
                    TreasuryStore.PurgeOwnerForTest(guild);
                }
            });

            Check("Guild chat: setopen without on or off changes nothing, and a leave refreshes the members who stay", () =>
            {
                var handle = typeof(Features.Guilds.Patches.Patch_PM_Chat_GuildCommands).GetMethod("HandleCommand",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                if (handle == null) return (false, "HandleCommand not found");
                string owner = Fresh("gco");
                string guild = "Chatopen " + Guid.NewGuid().ToString("N").Substring(0, 6);
                ServerClient client = Client(owner);
                bool hadEnforcement = Features.Enforcement.EnforcementConfig.Current.Enabled;
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(owner, guild, out string why)) return (false, "seed: " + why);
                    if (!GuildStore.SetOpenJoin(owner, true, out why)) return (false, "open: " + why);
                    SubProtocol.KmhHandshakeHandler.MarkCompatible(client);
                    Features.Enforcement.EnforcementConfig.Current.Enabled = false;
                    handle.Invoke(null, new object[] { client, "/kmh guild setopen" });
                    bool stillOpen = GuildStore.BuildEnvelopeFor(owner).Guild?.OpenJoin == true;
                    handle.Invoke(null, new object[] { client, "/kmh guild setopen off" });
                    bool closed = GuildStore.BuildEnvelopeFor(owner).Guild?.OpenJoin == false;
                    bool refresh = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Guilds.GuildHandler", "OnLeave").Contains("BroadcastToGuild")
                                && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Guilds.Patches.Patch_PM_Chat_GuildCommands", "HandleLeave").Contains("BroadcastToGuild");
                    bool ok = stillOpen && closed && refresh;
                    return (ok, $"bare setopen kept it open={stillOpen}, 'off' closed it={closed}, leave refreshes the rest={refresh}");
                }
                finally
                {
                    Features.Enforcement.EnforcementConfig.Current.Enabled = hadEnforcement;
                    GuildStore.Leave(owner, out _);
                    TreasuryStore.PurgeOwnerForTest(guild);
                }
            });

            Check("Freeze undo: needs a freeze, takes back donations still in the guild vault once, and clears the account's own treasury", () =>
            {
                string cheat = Fresh("frzu"), owner = Fresh("frzo");
                string guild = "Clawback " + Guid.NewGuid().ToString("N").Substring(0, 6);
                var lines = new List<string>();
                void Undo(string mode) => KmhEconomyGuardCommands.Freeze(new[] { "freeze", cheat, "undo", mode }, "selftest", lines.Add);
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(owner, guild, out string why)) return (false, "seed: " + why);
                    TreasuryStore.DepositGuildSilverOnce(guild, "selftest-seed-" + Guid.NewGuid().ToString("N"), 800, owner, "selftest seed");
                    Features.Guilds.Contributions.KmhGuildContributionLedger.RecordSilver(guild, cheat, 500);
                    if (!TreasuryStore.DepositSilver(cheat, 1234, "selftest seed")) return (false, "seed deposit refused");
                    Undo("confirm");
                    long unfrozen = TreasuryStore.GetGuildSilver(guild);
                    KmhEconomyGuard.Freeze(cheat, "selftest", "selftest", out _);
                    Undo("dry");
                    long dry = TreasuryStore.GetGuildSilver(guild);
                    Undo("confirm");
                    long undone = TreasuryStore.GetGuildSilver(guild);
                    long net = Features.Guilds.Contributions.KmhGuildContributionLedger.SummaryFor(guild, cheat).Silver;
                    long personal = TreasuryStore.GetPersonalSilver(cheat);
                    Undo("confirm");
                    bool saidOnce = lines.Any(l => l.StartsWith("Already undone", StringComparison.Ordinal));
                    bool ok = unfrozen == 800 && dry == 800 && undone == 300 && net == 0 && personal == 0 && saidOnce
                           && TreasuryStore.GetGuildSilver(guild) == 300;
                    return (ok, $"unfrozen={unfrozen} dry={dry} undone={undone} netDonated={net} personal={personal} secondUndoRefused={saidOnce}");
                }
                finally
                {
                    KmhEconomyGuard.ResetForTest();
                    Transactions.KmhTransactionRepository.AbortAllFor(owner);
                    GuildStore.Leave(owner, out _);
                    TreasuryStore.PurgeOwnerForTest(owner);
                    TreasuryStore.PurgeOwnerForTest(cheat);
                    TreasuryStore.PurgeOwnerForTest(guild);
                }
            });

            // The ledger knew only donations, so a donor who took theirs back out was clawed back from the others' silver.
            Check("Freeze undo: silver the frozen member already withdrew is not taken again from the other members", () =>
            {
                string cheat = Fresh("frzd"), other = Fresh("frzq");
                string guild = "Withdrawn " + Guid.NewGuid().ToString("N").Substring(0, 6);
                var lines = new List<string>();
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(cheat, guild, out string why)) return (false, "seed: " + why);
                    // A member: a wipe empties a guild its target is alone in, which would take the 800 whatever the clawback did.
                    if (!GuildStore.SetOpenJoin(cheat, true, out why) || !GuildStore.JoinGuild(other, guild, out why)) return (false, "join: " + why);
                    TreasuryStore.DepositGuildSilverOnce(guild, "selftest-seed-" + Guid.NewGuid().ToString("N"), 800, other, "selftest seed");
                    TreasuryStore.DepositGuildSilverOnce(guild, "selftest-seed-" + Guid.NewGuid().ToString("N"), 500, cheat, "selftest seed");
                    Features.Guilds.Contributions.KmhGuildContributionLedger.RecordSilver(guild, cheat, 500);
                    if (!GuildStore.WithdrawFromGuild(cheat, 500, out string drew)) return (false, "withdraw: " + drew);
                    KmhEconomyGuard.Freeze(cheat, "selftest", "selftest", out _);
                    KmhEconomyGuardCommands.Freeze(new[] { "freeze", cheat, "undo", "confirm" }, "selftest", lines.Add);
                    long vault = TreasuryStore.GetGuildSilver(guild);
                    bool ok = vault == 800;
                    return (ok, ok ? "the others' 800 stayed in the vault" : $"the vault holds {vault} of the others' 800 - IT CLAWED BACK SILVER THE MEMBER HAD ALREADY TAKEN");
                }
                finally
                {
                    KmhEconomyGuard.ResetForTest();
                    Features.Economy.EconomyResetStore.Forget(cheat);
                    GuildStore.Leave(other, out _);
                    GuildStore.Leave(cheat, out _);
                    TreasuryStore.PurgeOwnerForTest(cheat);
                    TreasuryStore.PurgeOwnerForTest(other);
                    TreasuryStore.PurgeOwnerForTest(guild);
                }
            });

            // Marked done, a second 'undo confirm' is refused, so the half that did not land could never be finished.
            Check("Freeze undo: an undo whose wipe could not run is not marked done, so it can be run again", () =>
            {
                string cheat = Fresh("frzw"), other = Fresh("frzx");
                var lines = new List<string>();
                try
                {
                    if (!TreasuryStore.DepositSilver(cheat, 900, "selftest seed")) return (false, "seed deposit refused");
                    KmhEconomyGuard.Freeze(cheat, "selftest", "selftest", out _);
                    // Another reset already open: wipe-economy refuses to start, as it does when a reset is still running.
                    if (!Features.Economy.KmhEconomyReset.Begin(other, "", out string why)) return (false, "begin: " + why);
                    KmhEconomyGuardCommands.Freeze(new[] { "freeze", cheat, "undo", "confirm" }, "selftest", lines.Add);
                    bool notMarked = (KmhEconomyGuard.FreezeOf(cheat)?.UndoneAtUnix ?? -1) == 0;
                    bool untouched = TreasuryStore.GetPersonalSilver(cheat) == 900;
                    bool ok = notMarked && untouched;
                    return (ok, $"notMarkedUndone={notMarked} treasuryUntouched={untouched}");
                }
                finally
                {
                    Features.Economy.KmhEconomyReset.ResetForTest();
                    Features.Economy.EconomyResetStore.Forget(other);
                    Features.Economy.EconomyResetStore.Forget(cheat);
                    KmhEconomyGuard.ResetForTest();
                    TreasuryStore.PurgeOwnerForTest(cheat);
                }
            });

            // The ledger is keyed by name, so a guild re-founded under an old one would pay for the old guild's donations.
            Check("Freeze undo: donations to an earlier guild of the same name are not taken from the guild holding it now", () =>
            {
                string cheat = Fresh("frzr"), owner = Fresh("frzn");
                string guild = "Refounded " + Guid.NewGuid().ToString("N").Substring(0, 6);
                var lines = new List<string>();
                try
                {
                    Features.Guilds.Contributions.KmhGuildContributionLedger.RecordSilver(guild, cheat, 500);
                    System.Threading.Thread.Sleep(20);
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(owner, guild, out string why)) return (false, "seed: " + why);
                    TreasuryStore.DepositGuildSilverOnce(guild, "selftest-seed-" + Guid.NewGuid().ToString("N"), 800, owner, "selftest seed");
                    KmhEconomyGuard.Freeze(cheat, "selftest", "selftest", out _);
                    KmhEconomyGuardCommands.Freeze(new[] { "freeze", cheat, "undo", "confirm" }, "selftest", lines.Add);
                    long vault = TreasuryStore.GetGuildSilver(guild);
                    bool ok = vault == 800;
                    return (ok, ok ? "the new guild kept all 800" : $"the new guild holds {vault} of 800 - IT PAID FOR THE OLD GUILD'S DONATIONS");
                }
                finally
                {
                    KmhEconomyGuard.ResetForTest();
                    Features.Economy.EconomyResetStore.Forget(cheat);
                    GuildStore.Leave(owner, out _);
                    TreasuryStore.PurgeOwnerForTest(owner);
                    TreasuryStore.PurgeOwnerForTest(cheat);
                    TreasuryStore.PurgeOwnerForTest(guild);
                }
            });

            Check("Freeze undo: donations from before the season reset emptied the vault are not taken from this season's members", () =>
            {
                string cheat = Fresh("frzs"), owner = Fresh("frzm");
                string guild = "Seasoned " + Guid.NewGuid().ToString("N").Substring(0, 6);
                string file = Persistence.KmhDataPaths.SeasonsFile;
                Features.Seasons.SeasonStore.SaveToDisk();
                byte[] keep = System.IO.File.Exists(file) ? System.IO.File.ReadAllBytes(file) : null;
                var lines = new List<string>();
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(owner, guild, out string why)) return (false, "seed: " + why);
                    Features.Guilds.Contributions.KmhGuildContributionLedger.RecordSilver(guild, cheat, 500);
                    System.Threading.Thread.Sleep(20);
                    Features.Seasons.SeasonStore.RollSeason();
                    TreasuryStore.DepositGuildSilverOnce(guild, "selftest-seed-" + Guid.NewGuid().ToString("N"), 800, owner, "selftest seed");
                    Features.Guilds.Contributions.KmhGuildContributionLedger.RecordSilver(guild, cheat, 200);
                    KmhEconomyGuard.Freeze(cheat, "selftest", "selftest", out _);
                    KmhEconomyGuardCommands.Freeze(new[] { "freeze", cheat, "undo", "confirm" }, "selftest", lines.Add);
                    long vault = TreasuryStore.GetGuildSilver(guild);
                    bool ok = vault == 600;
                    return (ok, ok ? "took this season's 200, left last season's 500 alone"
                                   : $"the guild holds {vault} of 800, expected 600 - " + (vault < 600 ? "IT TOOK LAST SEASON'S DONATIONS FROM THIS SEASON'S MEMBERS" : "this season's donation was not taken back"));
                }
                finally
                {
                    KmhEconomyGuard.ResetForTest();
                    Features.Economy.EconomyResetStore.Forget(cheat);
                    GuildStore.Leave(owner, out _);
                    TreasuryStore.PurgeOwnerForTest(owner);
                    TreasuryStore.PurgeOwnerForTest(cheat);
                    TreasuryStore.PurgeOwnerForTest(guild);
                    if (keep != null) System.IO.File.WriteAllBytes(file, keep);
                    Features.Seasons.SeasonStore.LoadFromDisk();
                }
            });

            Check("Economy guard: a freeze and a staff allowance survive a reload", () =>
            {
                string u = Fresh("frzp");
                try
                {
                    KmhEconomyGuard.Freeze(u, "selftest", "selftest", out bool saved);
                    KmhEconomyGuard.Allow(u, 500, 24, "selftest", out bool allowSaved);
                    KmhEconomyGuard.Reload();
                    bool ok = saved && allowSaved && KmhEconomyGuard.IsFrozen(u) && KmhEconomyGuard.AllowanceFor(u) == 500;
                    return (ok, $"saved={saved}/{allowSaved} frozenAfterReload={KmhEconomyGuard.IsFrozen(u)} allowance={KmhEconomyGuard.AllowanceFor(u)}");
                }
                finally { KmhEconomyGuard.Unfreeze(u, out _); KmhEconomyGuard.ResetForTest(); }
            });
        }

        // An animated WebP's header can under-report its frames, and decoding them all at once is the bomb.
        private static void WebpFrameBomb(Action<string, Func<(bool, string)>> Check)
        {
            byte[] AnimatedWebp(int frames)
            {
                using (var img = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(16, 16))
                {
                    for (int i = 1; i < frames; i++) img.Frames.AddFrame(img.Frames.RootFrame);
                    using (var ms = new System.IO.MemoryStream())
                    {
                        img.Save(ms, new SixLabors.ImageSharp.Formats.Webp.WebpEncoder { FileFormat = SixLabors.ImageSharp.Formats.Webp.WebpFileFormatType.Lossless });
                        return ms.ToArray();
                    }
                }
            }

            Check("Media: an animated WebP's frames are counted from the file itself and refused before any decode", () =>
            {
                var cfg = new Features.Media.MediaConfig();
                int over = cfg.Images.MaxFrames + 3;
                byte[] bomb = AnimatedWebp(over);
                int counted = Features.Media.KmhMediaTranscode.WebpFrameCount(bomb);
                var res = Features.Media.KmhMediaTranscode.Convert(bomb, cfg);
                bool refused = !res.Ok && (res.Error ?? "").Contains("too many frames");
                // With every decoder slot taken, only a refusal made before decoding can still answer "too many frames".
                TimeSpan had = Features.Media.KmhMediaTranscode.DecodeWait;
                Features.Media.KmhMediaTranscode.DecodeWait = TimeSpan.FromMilliseconds(50);
                Features.Media.KmhMediaTranscode.Result early;
                try
                {
                    using (Features.Media.KmhMediaTranscode.HoldDecodeSlotsForTest(Features.Media.KmhMediaTranscode.MaxConcurrentDecodes))
                        early = Features.Media.KmhMediaTranscode.Convert(bomb, cfg);
                }
                finally { Features.Media.KmhMediaTranscode.DecodeWait = had; }
                bool beforeDecode = !early.Ok && (early.Error ?? "").Contains("too many frames");
                return (counted == over && refused && beforeDecode,
                        $"frames={over} counted={counted} ok={res.Ok} '{res.Error}' beforeDecode={beforeDecode} ('{early.Error}')");
            });

            Check("Media: decodes share a small fixed number of slots, so a burst of resolves cannot pile up", () =>
            {
                var cfg = new Features.Media.MediaConfig();
                byte[] still = AnimatedWebp(1);
                TimeSpan had = Features.Media.KmhMediaTranscode.DecodeWait;
                Features.Media.KmhMediaTranscode.DecodeWait = TimeSpan.FromMilliseconds(50);
                try
                {
                    Features.Media.KmhMediaTranscode.Result busy;
                    using (Features.Media.KmhMediaTranscode.HoldDecodeSlotsForTest(Features.Media.KmhMediaTranscode.MaxConcurrentDecodes))
                        busy = Features.Media.KmhMediaTranscode.Convert(still, cfg);
                    var free = Features.Media.KmhMediaTranscode.Convert(still, cfg);
                    bool pass = !busy.Ok && (busy.Error ?? "").Contains("busy") && free.Ok;
                    return (pass, $"whileFull ok={busy.Ok} '{busy.Error}'; afterwards ok={free.Ok} '{free.Error}'");
                }
                finally { Features.Media.KmhMediaTranscode.DecodeWait = had; }
            });
        }

        // The site-catalog fingerprint is broadcast by the server, so it proves nothing; label intake needs bounds.
        private static void CatalogIntake(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Site catalog: a push under the published fingerprint cannot replace the catalog; a repeat is a no-op", () =>
            {
                List<Features.Sites.Dto.SiteOutputMetadata> Meta(string cat, string label) => new List<Features.Sites.Dto.SiteOutputMetadata>
                {
                    new Features.Sites.Dto.SiteOutputMetadata { DefName = "Steel", Label = label, Categories = new List<string> { cat } },
                    new Features.Sites.Dto.SiteOutputMetadata { DefName = "WoodLog", Label = label, Categories = new List<string> { "ResourcesRaw" } },
                };
                try
                {
                    Features.Sites.SiteCatalogStore.ResetForTest();
                    var first = Features.Sites.SiteCatalogStore.Accept(Fresh("sc"), "fp-selftest", 1, 1, Meta("ResourcesRaw", "steel"), out _);
                    var forged = Features.Sites.SiteCatalogStore.Accept(Fresh("sc"), "fp-selftest", 1, 1, Meta("Weapons", "steel"), out string fwhy);
                    var again = Features.Sites.SiteCatalogStore.Accept(Fresh("sc"), "fp-selftest", 1, 1, Meta("ResourcesRaw", "Stahl"), out string awhy);
                    var huge = Features.Sites.SiteCatalogStore.Accept(Fresh("sc"), "fp-selftest", 1, Features.Sites.SiteCatalogStore.MaxChunks + 1, Meta("x", "y"), out _);
                    string steelFamily = Features.Sites.SiteCatalogStore.Lookup("Steel")?.Categories?[0] ?? "";
                    bool pass = first == Features.Sites.SiteCatalogStore.PushResult.Accepted
                             && forged == Features.Sites.SiteCatalogStore.PushResult.Rejected
                             && again == Features.Sites.SiteCatalogStore.PushResult.Ignored
                             && huge == Features.Sites.SiteCatalogStore.PushResult.Ignored && steelFamily == "ResourcesRaw";
                    return (pass, $"first={first} forged={forged} ('{fwhy}') repeat={again} ('{awhy}') oversized={huge} steelStill={steelFamily}");
                }
                finally
                {
                    Features.Sites.SiteCatalogStore.ResetForTest();
                    Features.Sites.SiteCatalogStore.LoadFromDisk();
                }
            });

            Check("Site catalog: a push in progress is bounded in characters, and so are all of them together", () =>
            {
                long each = Features.Sites.SiteCatalogStore.MaxPendingChars - 16;
                string blob = new string('c', (int)each);
                List<Features.Sites.Dto.SiteOutputMetadata> Chunk(int copies)
                {
                    var l = new List<Features.Sites.Dto.SiteOutputMetadata>();
                    for (int i = 0; i < copies; i++) l.Add(new Features.Sites.Dto.SiteOutputMetadata { DefName = "Steel", Label = "s", Categories = new List<string> { blob } });
                    return l;
                }
                try
                {
                    Features.Sites.SiteCatalogStore.ResetForTest();
                    var single = Features.Sites.SiteCatalogStore.Accept(Fresh("pc"), "fp-pending", 1, 2, Chunk(2), out string singleWhy);
                    int fit = (int)(Features.Sites.SiteCatalogStore.MaxPendingCharsTotal / each), held = 0;
                    var last = Features.Sites.SiteCatalogStore.PushResult.Accumulating;
                    string lastWhy = "";
                    for (int i = 0; i <= fit; i++)
                    {
                        last = Features.Sites.SiteCatalogStore.Accept(Fresh("pt"), "fp-pending", 1, 2, Chunk(1), out lastWhy);
                        if (last == Features.Sites.SiteCatalogStore.PushResult.Accumulating) held++;
                    }
                    long total = Features.Sites.SiteCatalogStore.PendingCharsForTest();
                    bool ok = single == Features.Sites.SiteCatalogStore.PushResult.Ignored && held == fit
                           && last == Features.Sites.SiteCatalogStore.PushResult.Ignored && total <= Features.Sites.SiteCatalogStore.MaxPendingCharsTotal;
                    return (ok, $"onePush={single} ('{singleWhy}') heldTogether={held}/{fit} next={last} ('{lastWhy}') pendingChars={total}");
                }
                finally
                {
                    Features.Sites.SiteCatalogStore.ResetForTest();
                    Features.Sites.SiteCatalogStore.LoadFromDisk();
                }
            });

            Check("Item labels: intake is bounded per push, per player and per entry, and only new fungible defs compact the vaults", () =>
            {
                var c = Client(Fresh("il"));
                bool oversizedPush = Features.ItemLabels.ItemLabelsHandler.Admit(c, Features.ItemLabels.ItemLabelsHandler.MaxEntriesPerPush + 1);
                int admitted = 0;
                var d = Client(Fresh("il"));
                for (int i = 0; i < Features.ItemLabels.ItemLabelsHandler.MaxPushesPerWindow + 3; i++)
                    if (Features.ItemLabels.ItemLabelsHandler.Admit(d, 10)) admitted++;
                string longKey = new string('k', Features.ItemLabels.ItemLabelCache.MaxKeyLength + 1);
                Features.ItemLabels.ItemLabelCache.Apply(new Dictionary<string, string> { [longKey] = "x" });
                bool longKept = Features.ItemLabels.ItemLabelCache.LabelFor(longKey) == "x";

                string fdef = "KmhSelftestFungible" + Guid.NewGuid().ToString("N").Substring(0, 6);
                var e = Client(Fresh("il"));
                object push = new { labels = new Dictionary<string, string> { [fdef] = "thing" }, fungible = new[] { fdef }, chunk_index = 1, chunk_total = 1 };
                int before = Features.ItemLabels.ItemLabelsHandler.CompactionsRequested;
                Features.ItemLabels.ItemLabelsHandler.PushForTest(e, SubProtocol.KmhEnvelope.ParseForTest(push));
                Features.ItemLabels.ItemLabelsHandler.PushForTest(e, SubProtocol.KmhEnvelope.ParseForTest(push));
                int compactions = Features.ItemLabels.ItemLabelsHandler.CompactionsRequested - before;

                bool pass = !oversizedPush && admitted == Features.ItemLabels.ItemLabelsHandler.MaxPushesPerWindow && !longKept && compactions == 1;
                return (pass, $"oversizedPush={oversizedPush} admitted={admitted}/{Features.ItemLabels.ItemLabelsHandler.MaxPushesPerWindow + 3} longKeyKept={longKept} compactions={compactions}");
            });

            // As a client sends them: 800 labels a chunk, each plain resource among them flagged fungible too.
            Check("Item labels: a full chunk of plain resources, every one flagged fungible, is taken", () =>
            {
                string id = Guid.NewGuid().ToString("N").Substring(0, 6);
                var labels = new Dictionary<string, string>();
                for (int i = 0; i < 800; i++) labels["KmhSelftestRes" + id + "_" + i] = "resource " + i;
                var c = Client(Fresh("ilf"));
                Features.ItemLabels.ItemLabelsHandler.PushForTest(c, SubProtocol.KmhEnvelope.ParseForTest(
                    new { labels, fungible = new List<string>(labels.Keys), chunk_index = 1, chunk_total = 1 }));
                int kept = 0;
                foreach (KeyValuePair<string, string> kv in labels) if (Features.ItemLabels.ItemLabelCache.LabelFor(kv.Key) == kv.Value) kept++;
                return (kept == labels.Count, $"{kept} of {labels.Count} labels kept");
            });

            Check("Item catalog: a whole push that matches its own fingerprint is remembered and named in the hello; a partial or forged one is not", () =>
            {
                string id = Guid.NewGuid().ToString("N").Substring(0, 6);
                string d1 = "KmhSelftestAbs1" + id, d2 = "KmhSelftestAbs2" + id, d3 = "KmhSelftestAbs3" + id, d4 = "KmhSelftestAbs4" + id;
                var c = Client(Fresh("abs"));
                string L = Features.ItemLabels.ItemLabelCache.KindLabels;
                var whole = new Dictionary<string, string> { [d1] = "first thing", [d2] = "second thing" };
                string fp = Features.ItemLabels.ItemLabelCache.FingerprintOf(whole, new[] { d1 });
                bool Held(string f) => Features.ItemLabels.ItemLabelCache.Absorbed().Contains(L + ":" + f);
                SubProtocol.KmhEnvelope Chunk(Dictionary<string, string> labels, string[] fungible, int index, int total, string f)
                    => SubProtocol.KmhEnvelope.ParseForTest(new { labels, fungible, chunk_index = index, chunk_total = total, fingerprint = f });

                Features.ItemLabels.ItemLabelsHandler.PushForTest(c, Chunk(new Dictionary<string, string> { [d1] = "first thing" }, new[] { d1 }, 1, 2, fp));
                bool partialHeld = Held(fp);
                Features.ItemLabels.ItemLabelsHandler.PushForTest(c, Chunk(new Dictionary<string, string> { [d2] = "second thing" }, new string[0], 2, 2, fp));
                bool wholeHeld = Held(fp);

                // Someone else's fingerprint on different content is applied as usual but never vouched for.
                string borrowed = Features.ItemLabels.ItemLabelCache.FingerprintOf(new Dictionary<string, string> { [d4] = "honest" }, null);
                Features.ItemLabels.ItemLabelsHandler.PushForTest(c, Chunk(new Dictionary<string, string> { [d3] = "forged" }, new string[0], 1, 1, borrowed));
                bool forgedHeld = Held(borrowed);

                var hellos = new List<string>();
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                var enforcement = Features.Enforcement.EnforcementConfig.Current;
                bool hadEnforcement = enforcement.Enabled;
                try
                {
                    enforcement.Enabled = false;
                    SubProtocol.KmhRouter.OutboundForTest = (cl, kind, data) =>
                    {
                        if (kind != SubProtocol.KmhProtocol.Kind.Hello) return;
                        var have = Newtonsoft.Json.Linq.JObject.FromObject(data)["catalog_have"];
                        if (have != null) foreach (var t in have) hellos.Add((string)t);
                    };
                    SubProtocol.KmhHandshakeHandler.SendHelloTo(c);
                }
                finally { SubProtocol.KmhRouter.OutboundForTest = hadOut; enforcement.Enabled = hadEnforcement; }
                bool named = hellos.Contains(L + ":" + fp);

                // The patch side pins the same vector, so both ends hash a catalog identically.
                string vector = Features.ItemLabels.ItemLabelCache.FingerprintOf(new Dictionary<string, string> { ["Steel"] = "steel", ["WoodLog"] = "wood" }, new[] { "Steel" });
                // A kind whose file was deleted is not named, so clients send it again.
                List<string> afterLoss = Features.ItemLabels.ItemLabelCache.Held(new[] { "labels:a", "values:b", "conditions:c" }, labels: true, values: false, conditions: false);
                bool lossAsked = afterLoss.Count == 1 && afterLoss[0] == "labels:a";
                bool ok = !partialHeld && wholeHeld && !forgedHeld && named && vector == "2-d19611949149254786d3ee9a495aba2b" && lossAsked;
                return (ok, $"partial={partialHeld} whole={wholeHeld} forged={forgedHeld} namedInHello={named} vector={vector} "
                          + $"emptiedKindsDropped={lossAsked} ({string.Join(",", afterLoss)})");
            });

            Check("Item catalog: an unfinished push is held only up to a character budget, and dropping it frees its share", () =>
            {
                string id = Guid.NewGuid().ToString("N").Substring(0, 6), user = "KmhSelftestBudget" + id, L = Features.ItemLabels.ItemLabelCache.KindLabels;
                long before = Features.ItemLabels.ItemLabelsHandler.PendingCharsForTest;
                var small = new Dictionary<string, string> { ["KmhSelftestSmall" + id] = "small thing" };
                Features.ItemLabels.ItemLabelsHandler.Track(user, L, "fp-small-" + id, 1, 2, small, null);
                bool smallHeld = Features.ItemLabels.ItemLabelsHandler.PendingForTest(user, L);
                long smallChars = Features.ItemLabels.ItemLabelsHandler.PendingCharsForTest - before;

                int half = (int)(Features.ItemLabels.ItemLabelsHandler.MaxPendingChars / 2) + 1;
                var big = new Dictionary<string, string> { ["KmhSelftestBigA" + id] = new string('a', half), ["KmhSelftestBigB" + id] = new string('b', half) };
                Features.ItemLabels.ItemLabelsHandler.Track(user, L, "fp-big-" + id, 1, 2, big, null);
                bool bigHeld = Features.ItemLabels.ItemLabelsHandler.PendingForTest(user, L);
                long after = Features.ItemLabels.ItemLabelsHandler.PendingCharsForTest - before;

                bool ok = smallHeld && smallChars == small.Keys.First().Length + "small thing".Length && !bigHeld && after == 0;
                return (ok, $"smallHeld={smallHeld} smallChars={smallChars} bigHeld={bigHeld} charsLeft={after}");
            });

            Check("Item catalog: an entry must be a def name with plain text and a believable value", () =>
            {
                string id = Guid.NewGuid().ToString("N").Substring(0, 8);
                string good = "KmhSelftestCat" + id, marked = good + "Marked", piped = good + "Piped", spaced = good + " Spaced";
                string absurd = good + "Absurd", top = good + "Top", tag = "<b>" + good, broken = good + "Broken";
                Features.ItemLabels.ItemLabelCache.Apply(new Dictionary<string, string>
                {
                    [good] = "Plain thing 7", [marked] = "<color=red>x</color>", [piped] = "a|b", [spaced] = "x", [tag] = "x", [broken] = "a\nb",
                });
                Features.ItemLabels.ItemLabelCache.ApplyValues(new Dictionary<string, long> { [good] = 120, [absurd] = long.MaxValue, [top] = 1_000_000_000, [tag] = 5 });
                Features.ItemLabels.WeatherDefCache.Apply(new Dictionary<string, string> { [good] = "Fog 7", [tag] = "x", [marked] = "<b>x</b>" });

                bool plain = Features.ItemLabels.ItemLabelCache.LabelFor(good) == "Plain thing 7" && Features.ItemLabels.ItemLabelCache.BaseValue(good) == 120;
                bool textRefused = Features.ItemLabels.ItemLabelCache.LabelFor(marked) == marked && Features.ItemLabels.ItemLabelCache.LabelFor(piped) == piped
                                && Features.ItemLabels.ItemLabelCache.LabelFor(broken) == broken;
                bool keysRefused = Features.ItemLabels.ItemLabelCache.LabelFor(spaced) == spaced && Features.ItemLabels.ItemLabelCache.LabelFor(tag) == tag
                                && Features.ItemLabels.ItemLabelCache.BaseValue(tag) == 0;
                bool values = Features.ItemLabels.ItemLabelCache.BaseValue(absurd) == 0 && Features.ItemLabels.ItemLabelCache.BaseValue(top) == 1_000_000_000;
                var weather = new Dictionary<string, string>();
                foreach (KeyValuePair<string, string> kv in Features.ItemLabels.WeatherDefCache.All()) weather[kv.Key] = kv.Value;
                bool pool = weather.ContainsKey(good) && !weather.ContainsKey(tag) && !weather.ContainsKey(marked);
                return (plain && textRefused && keysRefused && values && pool,
                        $"plain={plain} textRefused={textRefused} keysRefused={keysRefused} values={values} weather={pool}");
            });

            Check("World quests: a def the established catalog does not know is never a catalog target", () =>
            {
                string id = Guid.NewGuid().ToString("N").Substring(0, 8);
                string real = "KmhSelftestReal" + id, fake = "KmhSelftestFake" + id;
                const long band = 7_654_321;
                Features.ItemLabels.ItemLabelCache.Apply(new Dictionary<string, string> { [real] = "Real thing", [fake] = "Fake thing" });
                Features.ItemLabels.ItemLabelCache.ApplyValues(new Dictionary<string, long> { [real] = band, [fake] = band });
                (int real, int fake) Draws()
                {
                    var rng = new Random(1);
                    int r1 = 0, f1 = 0;
                    for (int i = 0; i < 64; i++)
                    {
                        var pick = Features.ItemLabels.ItemLabelCache.RandomDeliverable(band, band, rng);
                        if (pick?.defName == real) r1++;
                        if (pick?.defName == fake) f1++;
                    }
                    return (r1, f1);
                }
                try
                {
                    Features.Sites.SiteCatalogStore.ResetForTest();
                    (int realBefore, int fakeBefore) = Draws();
                    var known = new List<Features.Sites.Dto.SiteOutputMetadata> { new Features.Sites.Dto.SiteOutputMetadata { DefName = real, Label = "Real thing" } };
                    Features.Sites.SiteCatalogStore.Accept(Fresh("wq"), "fp-worldquest", 1, 1, known, out _);
                    (int realAfter, int fakeAfter) = Draws();
                    bool ok = realBefore > 0 && fakeBefore > 0 && realAfter == 64 && fakeAfter == 0;
                    return (ok, $"noCatalog real={realBefore} fake={fakeBefore}; established real={realAfter} fake={fakeAfter}");
                }
                finally
                {
                    Features.Sites.SiteCatalogStore.ResetForTest();
                    Features.Sites.SiteCatalogStore.LoadFromDisk();
                }
            });

            Check("Site catalog: a push is bounded by what it holds, not only its row count, and a real one still lands", () =>
            {
                string big = new string('t', 18 * 1024 * 1024);
                var fields = new (string Name, Func<Features.Sites.Dto.SiteOutputMetadata> Make)[]
                {
                    ("def",   () => new Features.Sites.Dto.SiteOutputMetadata { DefName = big }),
                    ("label", () => new Features.Sites.Dto.SiteOutputMetadata { DefName = "Steel", Label = big }),
                    ("food",  () => new Features.Sites.Dto.SiteOutputMetadata { DefName = "Steel", FoodType = big }),
                    ("cats",  () => new Features.Sites.Dto.SiteOutputMetadata { DefName = "Steel", Categories = new List<string> { big } }),
                    ("stuff", () => new Features.Sites.Dto.SiteOutputMetadata { DefName = "Steel", StuffCategories = new List<string> { big } }),
                    ("tags",  () => new Features.Sites.Dto.SiteOutputMetadata { DefName = "Steel", Tags = new List<string> { big } }),
                };
                List<Features.Sites.Dto.SiteOutputMetadata> Real(string def) => new List<Features.Sites.Dto.SiteOutputMetadata>
                    { new Features.Sites.Dto.SiteOutputMetadata { DefName = def, Label = def, Categories = new List<string> { "ResourcesRaw" } } };
                string player = Fresh("sc");
                try
                {
                    Features.Sites.SiteCatalogStore.ResetForTest();
                    var missed = new List<string>();
                    foreach ((string name, Func<Features.Sites.Dto.SiteOutputMetadata> make) in fields)
                    {
                        string flooder = Fresh("sc");
                        var first = Features.Sites.SiteCatalogStore.Accept(flooder, "fp-fat", 1, 3, new List<Features.Sites.Dto.SiteOutputMetadata> { make() }, out _);
                        var second = Features.Sites.SiteCatalogStore.Accept(flooder, "fp-fat", 2, 3, new List<Features.Sites.Dto.SiteOutputMetadata> { make() }, out _);
                        if (first != Features.Sites.SiteCatalogStore.PushResult.Accumulating || second != Features.Sites.SiteCatalogStore.PushResult.Ignored) missed.Add(name);
                    }
                    bool none = !Features.Sites.SiteCatalogStore.HasCatalog;
                    var a = Features.Sites.SiteCatalogStore.Accept(player, "fp-real", 1, 2, Real("Steel"), out _);
                    var b = Features.Sites.SiteCatalogStore.Accept(player, "fp-real", 2, 2, Real("WoodLog"), out _);
                    bool ok = missed.Count == 0 && none && a == Features.Sites.SiteCatalogStore.PushResult.Accumulating && b == Features.Sites.SiteCatalogStore.PushResult.Accepted;
                    return (ok, $"uncounted=[{string.Join(",", missed)}] noCatalogYet={none} real={a}/{b}");
                }
                finally
                {
                    Features.Sites.SiteCatalogStore.ResetForTest();
                    Features.Sites.SiteCatalogStore.LoadFromDisk();
                }
            });
        }

        // A save renamed into place before reaching disk can leave an unreadable store that boots empty, server Ready.
        private static void DurableStores(Action<string, Func<(bool, string)>> Check)
        {
            Check("Stores: an irreplaceable file that loads unreadable is written down, and keeps KMH out of Ready", () =>
            {
                string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kmh-selftest-" + Guid.NewGuid().ToString("N"));
                System.IO.Directory.CreateDirectory(dir);
                string store = System.IO.Path.Combine(dir, "Precious.json"), cheap = System.IO.Path.Combine(dir, "Cheap.json");
                try
                {
                    JsonFileStore.DamageMarkerOverrideForTest = System.IO.Path.Combine(dir, "DAMAGED.txt");
                    JsonFileStore.IrreplaceableOverrideForTest = p => string.Equals(p, store, StringComparison.OrdinalIgnoreCase);
                    System.IO.File.WriteAllText(cheap, "{ not json");
                    JsonFileStore.TryLoad(cheap, out Dictionary<string, int> _);
                    bool quietForCheap = !JsonFileStore.DamageReported(out _);
                    System.IO.File.WriteAllText(store, "{ not json");
                    bool loaded = JsonFileStore.TryLoad(store, out Dictionary<string, int> _);
                    bool reported = JsonFileStore.DamageReported(out string why);
                    string marker = System.IO.File.Exists(JsonFileStore.DamageMarkerPath) ? System.IO.File.ReadAllText(JsonFileStore.DamageMarkerPath) : "";

                    string main = ReadSource("Main.cs");
                    int gate = main?.IndexOf("JsonFileStore.DamageReported(out string damage)", StringComparison.Ordinal) ?? -1;
                    int ready = main?.IndexOf("Maintenance.KmhReadiness.Ready();", StringComparison.Ordinal) ?? -1;
                    string save = ReadSource(System.IO.Path.Combine("Persistence", "JsonFileStore.cs")) ?? "";
                    bool flushed = save.Contains("fs.Flush(flushToDisk: true);") && save.IndexOf("fs.Flush(flushToDisk: true);", StringComparison.Ordinal)
                                   < save.IndexOf("File.Move(tmp, path, overwrite: true);", StringComparison.Ordinal);
                    bool classified = JsonFileStore.IrreplaceableLabel(KmhDataPaths.TreasuryMetaFile) != null
                                   && JsonFileStore.IrreplaceableLabel(KmhDataPaths.BansFile) != null
                                   && JsonFileStore.IrreplaceableLabel(KmhDataPaths.EconomyGuardFile) != null
                                   && JsonFileStore.IrreplaceableLabel(KmhDataPaths.ItemLabelsFile) == null;
                    bool pass = quietForCheap && !loaded && reported && marker.Contains("Precious.json") && gate > 0 && ready > gate && flushed && classified;
                    return (pass, $"cheapQuiet={quietForCheap} loaded={loaded} reported={reported} markerNamesFile={marker.Contains("Precious.json")} "
                                + $"gateBeforeReady={gate > 0 && ready > gate} flushedBeforeRename={flushed} treasuryIrreplaceable/labelsRegenerable={classified}");
                }
                finally
                {
                    JsonFileStore.DamageMarkerOverrideForTest = null;
                    JsonFileStore.IrreplaceableOverrideForTest = null;
                    try { System.IO.Directory.Delete(dir, true); } catch { }
                }
            });
        }

        // Matching and pricing read a gear stack's DefName and quality, while the recipient's game loads its blob.
        private static void GearBlobBinding(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Gear: a stack whose saved item is not the one it names is refused at deposit", () =>
            {
                Items.KmhThingPayload P(string def, int quality, int hp, string blob)
                    => new Items.KmhThingPayload { DefName = def, Quality = quality, HitPoints = hp, MaxHitPoints = 100, StackCount = 1, ScribeXml = blob };
                string honest = "<kmhthing><t Class=\"ThingWithComps\"><def>Gun_Revolver</def><quality>Excellent</quality><health>80</health></t></kmhthing>";
                string swapped = "<kmhthing><t Class=\"ThingWithComps\"><def>WoodLog</def></t></kmhthing>";
                string dtd = "<!DOCTYPE x [<!ENTITY a \"b\">]><kmhthing><t><def>Gun_Revolver</def></t></kmhthing>";
                bool okHonest = Items.KmhItemSafety.BlobMatches(P("Gun_Revolver", 5, 80, honest), out _);
                bool okSwap = Items.KmhItemSafety.BlobMatches(P("Gun_Revolver", 5, 80, swapped), out string swapWhy);
                bool okQuality = Items.KmhItemSafety.BlobMatches(P("Gun_Revolver", 7, 80, honest), out _)
                              || Items.KmhItemSafety.BlobMatches(P("Gun_Revolver", 0, 80, honest.Replace("Excellent", "Bogus")), out _)
                              || !Items.KmhItemSafety.BlobMatches(P("Gun_Revolver", 5, 80, honest.Replace("Excellent", " excellent ")), out _);
                bool okHp = Items.KmhItemSafety.BlobMatches(P("Gun_Revolver", 5, 100, honest), out _);
                bool okDtd = Items.KmhItemSafety.BlobMatches(P("Gun_Revolver", 5, 80, dtd), out _);
                string who = Fresh("gb");
                bool stored;
                try { stored = TreasuryStore.DepositPayload(who, P("Plasteel", 0, -1, swapped.Replace("WoodLog", "WoodLog"))); }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
                bool pass = okHonest && !okSwap && !okQuality && !okHp && !okDtd && !stored;
                return (pass, $"honest={okHonest} swapped={okSwap} ('{swapWhy}') quality={okQuality} hp={okHp} dtd={okDtd} depositedSwapped={stored}");
            });

            Check("Gear: a saved item hidden behind an XML namespace or a second <t> is refused, since the game loads it by bare name", () =>
            {
                Items.KmhThingPayload P(string blob)
                    => new Items.KmhThingPayload { DefName = "Steel", Quality = -1, HitPoints = -1, StackCount = 1, ScribeXml = blob };
                string decoy = "<t><def>Steel</def></t>";
                string nsFirst  = "<kmhthing><t xmlns=\"urn:x\" Class=\"Pawn\"><def>Mech_Scyther</def></t>" + decoy + "</kmhthing>";
                string nsOnly   = "<kmhthing><t xmlns=\"urn:x\" Class=\"Pawn\"><def>Mech_Scyther</def></t></kmhthing>";
                string prefixed = "<kmhthing xmlns:x=\"urn:x\"><x:t Class=\"Pawn\"><def>Mech_Scyther</def></x:t>" + decoy + "</kmhthing>";
                string twoPlain = "<kmhthing><t Class=\"Pawn\"><def>Mech_Scyther</def></t>" + decoy + "</kmhthing>";
                string nsAttr   = "<kmhthing xmlns:x=\"urn:x\"><t x:Class=\"Pawn\"><def>Steel</def></t></kmhthing>";
                string plain    = "<kmhthing>" + decoy + "</kmhthing>";
                string empty    = "<kmhthing></kmhthing>";
                string noItem   = "<thing Class=\"Apparel\"><def>Apparel_PowerArmor</def><stuff>Plasteel</stuff></thing>";
                bool refused = !Items.KmhItemSafety.BlobMatches(P(nsFirst), out string why) && !Items.KmhItemSafety.BlobMatches(P(nsOnly), out _)
                            && !Items.KmhItemSafety.BlobMatches(P(prefixed), out _) && !Items.KmhItemSafety.BlobMatches(P(twoPlain), out _)
                            && !Items.KmhItemSafety.BlobMatches(P(nsAttr), out _);
                bool kept = Items.KmhItemSafety.BlobMatches(P(plain), out _) && Items.KmhItemSafety.BlobMatches(P(empty), out _)
                         && Items.KmhItemSafety.BlobMatches(P(noItem), out _);
                return (refused && kept, $"namespaced/second <t> refused={refused} ('{why}'), plain and empty kept={kept}");
            });
        }

        // A world quest delivery must not take goods before anything names them, ignore a failed world save, or pay
        // rewards after its save with nothing recording that they are owed.
        private static void WorldDeliveryDurability(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            int SteelOf(string who) => TreasuryStore.GetSnapshotFor(who).Items.TryGetValue("Steel", out int n) ? n : 0;
            int OpenRows(string who)
            {
                int n = 0;
                foreach (Transactions.KmhTransaction t in Transactions.KmhTransactionRepository.Pending()) if (t.Player == who) n++;
                return n;
            }
            Features.World.Dto.ServerQuestDto NewQuest() => Features.World.WorldStore.CreateQuest(Features.World.Dto.ServerQuestDto.KindCooperative,
                Features.World.Dto.ServerQuestDto.ObjDeliver, "Steel", "selftest delivery", "probe", 5, 500, 60, reservedFromPool: 0);
            int Progress(long id)
            {
                foreach (Features.World.Dto.ServerQuestDto q in Features.World.WorldStore.AllQuestsForTest()) if (q.Id == id) return q.ProgressQty;
                return -1;
            }

            foreach (string phase in new[] { "taken", "credited" })
                Check($"World delivery: a crash at '{phase}' recovers to one outcome, and the reward is paid exactly once", () =>
                {
                    string who = Fresh("wd");
                    try
                    {
                        if (!TreasuryStore.DepositItem(who, "Steel", 10, "selftest seed")) return (false, "could not seed");
                        var q = NewQuest();
                        Features.World.WorldEngine.AtDeliveryPhaseForTest = p => { if (p == phase) throw new OperationCanceledException("died at " + p); };
                        try { Features.World.WorldEngine.ApplyDelivery(who, q.Id, "Steel", 5); }
                        catch (OperationCanceledException) { }
                        finally { Features.World.WorldEngine.AtDeliveryPhaseForTest = null; }
                        Transactions.KmhTransactionRepository.RecoverOnBoot();
                        Features.World.WorldEngine.ResumePendingPayouts();
                        Features.World.WorldEngine.ResumePendingPayouts();
                        int steel = SteelOf(who);
                        long silver = TreasuryStore.GetPersonalSilver(who);
                        bool credited = phase == "credited";
                        bool pass = credited ? steel == 5 && Progress(q.Id) == 5 && silver == 500 : steel == 10 && Progress(q.Id) == 0 && silver == 0;
                        return (pass && OpenRows(who) == 0, $"steel={steel} progress={Progress(q.Id)} reward={silver} openRows={OpenRows(who)}");
                    }
                    finally
                    {
                        Features.World.WorldEngine.AtDeliveryPhaseForTest = null;
                        TreasuryStore.PurgeOwnerForTest(who);
                    }
                });

            Check("World delivery: a crash after a reward lands but before it is marked paid does not pay it again", () =>
            {
                string who = Fresh("wd");
                try
                {
                    if (!TreasuryStore.DepositItem(who, "Steel", 10, "selftest seed")) return (false, "could not seed");
                    var q = NewQuest();
                    Features.World.WorldEngine.AtDeliveryPhaseForTest = p => { if (p == "reward-paid") throw new OperationCanceledException("died at " + p); };
                    try { Features.World.WorldEngine.ApplyDelivery(who, q.Id, "Steel", 5); }
                    catch (OperationCanceledException) { }
                    finally { Features.World.WorldEngine.AtDeliveryPhaseForTest = null; }
                    Features.World.WorldEngine.ResumePendingPayouts();
                    long silver = TreasuryStore.GetPersonalSilver(who);
                    return (silver == 500, $"reward={silver} (500 once)");
                }
                finally
                {
                    Features.World.WorldEngine.AtDeliveryPhaseForTest = null;
                    TreasuryStore.PurgeOwnerForTest(who);
                }
            });

            Check("World delivery: a world save that fails hands the goods back and credits nothing", () =>
            {
                string who = Fresh("wd");
                try
                {
                    if (!TreasuryStore.DepositItem(who, "Steel", 10, "selftest seed")) return (false, "could not seed");
                    var q = NewQuest();
                    bool ok;
                    using (JsonFileStore.FailWritesForTest(p => p == KmhDataPaths.WorldFile ? "injected: disk full" : null))
                        ok = Features.World.WorldEngine.ApplyDelivery(who, q.Id, "Steel", 5);
                    int steel = SteelOf(who);
                    return (!ok && steel == 10 && Progress(q.Id) == 0 && OpenRows(who) == 0, $"ok={ok} steel={steel} progress={Progress(q.Id)} openRows={OpenRows(who)}");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });
        }

        // Without pruning, the live transaction index keeps every row and spent key for the whole uptime.
        private static void LedgerGrowth(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Ledger: the live index drops old finished rows but keeps their keys spent; stale keys are evicted", () =>
            {
                var idx = new Transactions.KmhTransactionIndex();
                long now = DateTime.UtcNow.Ticks;
                string old = DateTime.UtcNow.AddHours(-3).ToString("o"), recent = DateTime.UtcNow.ToString("o");
                var rows = new List<Transactions.KmhTransaction>();
                for (int i = 0; i < 30; i++)
                {
                    var t = Transactions.KmhTransaction.Create(Fresh("lg"), "selftest", Transactions.KmhTxType.Sale, "row " + i);
                    t.RequestKey = "selftest-key-" + Guid.NewGuid().ToString("N");
                    t.Advance(Transactions.KmhTxState.Rejected);
                    t.UpdatedUtc = i < 25 ? old : recent;
                    rows.Add(t);
                    idx.Add(t);
                }
                int dropped = idx.PruneFinished(10, TimeSpan.FromHours(1), now);
                bool recentKept = idx.Get(rows[29].Id) != null;
                bool oldGone = idx.Get(rows[0].Id) == null;
                bool keySpent = idx.IsDuplicate(rows[0].RequestKey, now);
                bool keyExpires = !idx.IsDuplicate(rows[0].RequestKey, now + Transactions.KmhTransactionIndex.KeyLifetime.Ticks + 1);
                int evicted = idx.EvictStaleKeys(now + Transactions.KmhTransactionIndex.KeyLifetime.Ticks + 1);
                bool pass = dropped == 15 && idx.Count == 15 && recentKept && oldGone && keySpent && keyExpires && evicted == 15;
                return (pass, $"dropped={dropped} left={idx.Count} recentKept={recentKept} oldGone={oldGone} keyStillSpent={keySpent} "
                            + $"keyExpires={keyExpires} evicted={evicted}");
            });

            Check("Ledger: a confirmed delivery's row lets go of the goods it carried", () =>
            {
                string who = Fresh("lgc");
                var t = Transactions.KmhTransactionRepository.OpenDelivery(who, Transactions.KmhTxType.Withdrawal, "selftest", 5, null,
                    new[] { new Items.KmhThingPayload { DefName = "Gun_Revolver", StackCount = 1, ScribeXml = "<thing/>" } });
                if (t == null) return (false, "could not open a delivery row");
                t.DeliveryId = "selftest-delivery-" + Guid.NewGuid().ToString("N");
                Transactions.KmhTransactionRepository.Update(t);
                Transactions.KmhTransactionRepository.ConfirmDelivered(t.DeliveryId);
                bool confirmed = t.State == Transactions.KmhTxState.Confirmed;
                bool empty = t.EscrowPayloads.Count == 0 && t.EscrowSilver == 0;
                return (confirmed && empty, $"state={t.State} payloadsLeft={t.EscrowPayloads.Count} silverLeft={t.EscrowSilver}");
            });
        }

        // A save ticket taken after the snapshot lock lets an older snapshot land over a newer one, both reporting success.
        private static void SaveTickets(Action<string, Func<(bool, string)>> Check)
        {
            Check("Stores: every value store takes its save ticket inside the lock that snapshots it", () =>
            {
                // Found, not listed: a hand list missed six stores. These three write while still holding their lock.
                var underLock = new HashSet<string>(StringComparer.Ordinal) { "FederatedGuildStore.cs", "ConnectedTreasuryStore.cs", "FederationOutbox.cs" };
                string features = SourceDirectory("Features");
                if (features == null) return (false, "the Features source folder was not found");
                var bad = new List<string>(); var ticketed = new List<string>(); var exempted = new List<string>();
                foreach (string path in System.IO.Directory.GetFiles(features, "*.cs", System.IO.SearchOption.AllDirectories))
                {
                    string file = System.IO.Path.GetFileName(path);
                    if (file.Contains("SelfTest")) continue;
                    string src = System.Text.RegularExpressions.Regex.Replace(System.IO.File.ReadAllText(path), @"//[^\n]*", "");
                    System.Text.RegularExpressions.Match decl = System.Text.RegularExpressions.Regex.Match(src, @"static\s+\w+\s+SaveToDisk\(\s*\)");
                    if (!decl.Success) continue;
                    int plain = src.IndexOf("JsonFileStore.Save(", decl.Index, StringComparison.Ordinal);
                    int compact = src.IndexOf("JsonFileStore.SaveCompact(", decl.Index, StringComparison.Ordinal);
                    int sv = plain < 0 ? compact : compact < 0 ? plain : Math.Min(plain, compact);
                    if (sv < 0) continue;
                    string before = src.Substring(decl.Index, sv - decl.Index);
                    if (!before.Contains("lock (")) continue;
                    int end = src.IndexOf(");", sv, StringComparison.Ordinal);
                    bool hasTicket = end > sv && src.Substring(sv, end - sv).Contains(", seq") && before.Contains("JsonFileStore.NextSequence()");
                    if (hasTicket) { ticketed.Add(file); if (underLock.Contains(file)) bad.Add(file + " (exempt but ticketed: drop the exemption)"); }
                    else if (underLock.Contains(file)) exempted.Add(file);
                    else bad.Add(file);
                }
                foreach (string e in underLock) if (!exempted.Contains(e) && !bad.Exists(b => b.StartsWith(e, StringComparison.Ordinal))) bad.Add(e + " (exempt but no longer found)");
                string rec = ReadSource(System.IO.Path.Combine("Features", "Recovery", "RecoveryStore.cs")) ?? "";
                bool scoped = rec.Contains("_memoryOnly.Remove(r.Id)") && !rec.Contains("_memoryOnly.Clear();");
                bool ok = bad.Count == 0 && scoped && ticketed.Count >= 24;
                return (ok, bad.Count == 0 ? $"{ticketed.Count} stores ticketed, {exempted.Count} save under their lock; recovery clears only what it saved={scoped}"
                                           : "unticketed: " + string.Join(", ", bad));
            });
        }

        // An unbounded client string lands in files every save rewrites for everyone.
        private static void PersistedBounds(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Stores: oversized client strings are refused or cut before they are persisted", () =>
            {
                string huge = new string('z', 8_000);
                string owner = Fresh("pb"), buyer = Fresh("pb");
                string guild = "Bounds " + Guid.NewGuid().ToString("N").Substring(0, 6);
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(owner, guild, out string why)) return (false, "seed: " + why);
                    GuildStore.SetMotd(owner, huge);
                    int motd = GuildStore.BuildEnvelopeFor(owner).Guild?.Motd?.Length ?? -1;
                    bool invite = GuildStore.Invite(owner, huge, out _, out _);
                    bool item = TreasuryStore.DepositItem(owner, huge, 1, "selftest");
                    if (!TreasuryStore.DepositSilver(buyer, 5000, "selftest seed")) return (false, "could not seed");
                    long wantDef = Features.WantBoard.WantStore.Post(buyer, huge, 1, 10, 1, "public").id;
                    long wantVis = Features.WantBoard.WantStore.Post(buyer, "Steel", 1, 10, 1, huge).id;
                    string storedVis = "";
                    foreach (Features.WantBoard.Dto.WantDto w in Features.WantBoard.WantStore.AllForAdmin()) if (w.Id == wantVis) storedVis = w.Visibility;
                    Features.Mail.MailStore.TryPrepare(owner, huge, "s", "b", out _, out _, out string mailWhy);
                    var req = new Features.Treasury.Dto.TreasuryItemRequest { Payloads = new List<Items.KmhThingPayload>
                        { new Items.KmhThingPayload { DefName = "Steel", StackCount = 1, ScribeXml = new string('x', Features.Treasury.TreasuryHandler.MaxScribeChars + 1) } } };
                    string blobWhy = Features.Treasury.TreasuryHandler.ItemClaimRefusal(req, 5000, out _);
                    bool pass = motd >= 0 && motd < huge.Length && motd <= GuildStore.MaxMotdLength && !invite && !item && wantDef == 0
                             && storedVis == Features.Guilds.GuildVisibility.Public && (mailWhy ?? "").Contains("too long") && blobWhy != null;
                    return (pass, $"motd={motd} invite={invite} itemKey={item} wantDef={wantDef} storedVisibility='{storedVis}' mail='{mailWhy}' blob='{blobWhy}'");
                }
                finally
                {
                    Features.WantBoard.WantStore.PurgeBuyer(buyer);
                    GuildStore.Leave(owner, out _);
                    TreasuryStore.PurgeOwnerForTest(owner);
                    TreasuryStore.PurgeOwnerForTest(buyer);
                }
            });
        }

        // An extension's listing veto asked on the compact paths only would let gear listed by fingerprint skip it.
        private const string VetoedDef = "KmhSelftestVetoedGear";
        private static bool _vetoRegistered;

        private static void GearListingVeto(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            if (!_vetoRegistered)
            {
                _vetoRegistered = true;
                Extensibility.KmhHooks.Instance.OnMarketplaceListing(c => c.ItemDefName == VetoedDef ? KMH.Sdk.Server.Hooks.KmhHookVerdict.Deny("selftest veto") : KMH.Sdk.Server.Hooks.KmhHookVerdict.Allow);
                Extensibility.KmhHooks.Instance.OnAuctionListing(c => c.ItemDefName == VetoedDef ? KMH.Sdk.Server.Hooks.KmhHookVerdict.Deny("selftest veto") : KMH.Sdk.Server.Hooks.KmhHookVerdict.Allow);
            }
            Check("Listing vetoes: gear listed by fingerprint is asked the same veto, and comes back when refused", () =>
            {
                string seller = Fresh("vet");
                try
                {
                    if (!TreasuryStore.DepositPayload(seller, new Items.KmhThingPayload { DefName = VetoedDef, StackCount = 1, ScribeXml = "<thing/>" })) return (false, "could not seed");
                    string fp = TreasuryStore.StoredPayloadsForTest(seller)[0].Fingerprint;
                    long market = Features.Marketplace.MarketplaceStore.PostPayload(seller, fp, 1, 100, "public", 24, out string mwhy);
                    int afterMarket = TreasuryStore.StoredPayloadsForTest(seller).Count;
                    fp = TreasuryStore.StoredPayloadsForTest(seller)[0].Fingerprint;
                    var auction = Features.Auctions.AuctionStore.PostPayload(seller, fp, 1, 100, 10, 0, 24, "public");
                    int afterAuction = TreasuryStore.StoredPayloadsForTest(seller).Count;
                    bool pass = market == 0 && (mwhy ?? "").Contains("selftest veto") && afterMarket == 1
                             && auction.id == 0 && (auction.reason ?? "").Contains("selftest veto") && afterAuction == 1;
                    return (pass, $"market={market} '{mwhy}' gearBack={afterMarket}; auction={auction.id} '{auction.reason}' gearBack={afterAuction}");
                }
                finally
                {
                    Features.Marketplace.MarketplaceStore.PurgeSeller(seller);
                    Features.Auctions.AuctionStore.PurgeUser(seller);
                    TreasuryStore.PurgeOwnerForTest(seller);
                }
            });
        }

        // "/kmh guild withdraw" typed in chat is its own ingress and must honour the kill switch, toggle and freezes.
        private static void GuildChatIngress(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Guild chat commands: a withdraw typed in chat honours maintenance and the vault kill switch", () =>
            {
                var handle = typeof(Features.Guilds.Patches.Patch_PM_Chat_GuildCommands).GetMethod("HandleCommand",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                if (handle == null) return (false, "HandleCommand not found");
                string owner = Fresh("gco");
                string guild = "Chatgate " + Guid.NewGuid().ToString("N").Substring(0, 6);
                var client = Client(owner);
                Features.Economy.EconomyConfig had = null;
                bool? enforcing = null;
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(owner, guild, out string why)) return (false, "seed: " + why);
                    TreasuryStore.DepositGuildSilverOnce(guild, "selftest-seed-" + Guid.NewGuid().ToString("N"), 1000, owner, "selftest seed");
                    // Admitted, so each refusal below is the gate it names and not the handshake's.
                    SubProtocol.KmhHandshakeHandler.MarkCompatible(client);
                    enforcing = Features.Enforcement.EnforcementConfig.Current.Enabled;
                    Features.Enforcement.EnforcementConfig.Current.Enabled = false;

                    Maintenance.KmhMaintenanceGate.Enter(Maintenance.KmhMaintenanceReason.OwnerMaintenance);
                    try { handle.Invoke(null, new object[] { client, "/kmh guild withdraw 100" }); }
                    finally { Maintenance.KmhMaintenanceGate.Release(); }
                    long afterFreeze = TreasuryStore.GetGuildSilver(guild);

                    had = Features.Economy.EconomyConfig.ApplyForTest(new Features.Economy.EconomyConfig { DisableGuildTreasury = true });
                    bool storeRefused = !GuildStore.WithdrawFromGuild(owner, 100, out string disabledWhy);
                    handle.Invoke(null, new object[] { client, "/kmh guild withdraw 100" });
                    long afterDisabled = TreasuryStore.GetGuildSilver(guild);
                    Features.Economy.EconomyConfig.ApplyForTest(had); had = null;

                    var unshaken = Client(owner);
                    handle.Invoke(null, new object[] { unshaken, "/kmh guild withdraw 100" });
                    long afterUnshaken = TreasuryStore.GetGuildSilver(guild);
                    // The same account on a connection not yet admitted: still held for sign-in.
                    var waiting = new ServerClient(null, null, createListener: false);
                    waiting.GetData<UserFile>(new UserFile { Username = owner });
                    handle.Invoke(null, new object[] { waiting, "/kmh guild withdraw 100" });
                    long afterHeld = TreasuryStore.GetGuildSilver(guild);

                    handle.Invoke(null, new object[] { client, "/kmh guild withdraw 100" });
                    long afterNormal = TreasuryStore.GetGuildSilver(guild);
                    bool pass = afterFreeze == 1000 && storeRefused && afterDisabled == 1000 && afterUnshaken == 1000 && afterHeld == 1000 && afterNormal == 900;
                    return (pass, $"vault after freeze={afterFreeze} disabled={afterDisabled} (store refused={storeRefused}: {disabledWhy}) "
                                + $"unshaken={afterUnshaken} held={afterHeld} normal={afterNormal}");
                }
                finally
                {
                    if (enforcing.HasValue) Features.Enforcement.EnforcementConfig.Current.Enabled = enforcing.Value;
                    if (had != null) Features.Economy.EconomyConfig.ApplyForTest(had);
                    GuildStore.Leave(owner, out _);
                    TreasuryStore.ResetPersonal(owner);
                }
            });
        }

        // An unfinished reset, like every other boot recovery, must not run before the stores it purges are loaded.
        private static void BootOrder(Action<string, Func<(bool, string)>> Check)
        {
            Check("Boot: every store is loaded before any boot recovery runs", () =>
            {
                string src = ReadSource("Main.cs");
                if (src == null) return (false, "source not found beside the build - cannot check");
                int from = src.IndexOf("Features.Economy.EconomyResetStore.LoadFromDisk();", StringComparison.Ordinal);
                int to = src.IndexOf("KmhWorldDirector.Reconcile();", StringComparison.Ordinal);
                if (from < 0 || to < from) return (false, "boot block not found");
                string block = src.Substring(from, to - from);
                int lastLoad = block.LastIndexOf(".LoadFromDisk();", StringComparison.Ordinal);
                int firstRecover = int.MaxValue;
                foreach (string call in new[] { ".RecoverOnBoot();", ".RecoverPendingReserves();", ".RecoverPendingPayouts();" })
                {
                    int i = block.IndexOf(call, StringComparison.Ordinal);
                    if (i >= 0 && i < firstRecover) firstRecover = i;
                }
                if (firstRecover == int.MaxValue) return (false, "no recovery call found");
                string lastStore = block.Substring(0, lastLoad);
                lastStore = lastStore.Substring(lastStore.LastIndexOf('\n') + 1).Trim();
                return (lastLoad < firstRecover, $"last load '{lastStore}' @{lastLoad}, first recovery @{firstRecover}");
            });
        }

        internal static string SourceDirectory(string relative)
        {
            string dir = System.IO.Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd('\\', '/'));
            for (int i = 0; i < 8 && dir != null; i++)
            {
                string candidate = System.IO.Path.Combine(dir, "Source", relative);
                if (System.IO.Directory.Exists(candidate)) return candidate;
                dir = System.IO.Path.GetDirectoryName(dir);
            }
            return null;
        }

        internal static string ReadSource(string relative)
        {
            try
            {
                // BaseDirectory, not Assembly.Location, which is empty in the single-file publish.
                string dir = System.IO.Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd('\\', '/'));
                for (int i = 0; i < 8 && dir != null; i++)
                {
                    string candidate = System.IO.Path.Combine(dir, "Source", relative);
                    if (System.IO.File.Exists(candidate)) return System.IO.File.ReadAllText(candidate);
                    candidate = System.IO.Path.Combine(dir, relative);
                    if (System.IO.File.Exists(candidate)) return System.IO.File.ReadAllText(candidate);
                    dir = System.IO.Path.GetDirectoryName(dir);
                }
            }
            catch { }
            return null;
        }

        // An unmarked debit before delivery loses silver on a crash while recovery logs a refund it never made.
        private static void WithdrawalCrashWindows(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            long OwedSilver(string who)
            {
                long s = 0;
                foreach (Features.Delivery.OutboundDelivery d in Features.Delivery.DeliveryStore.OwedFor(who)) s += d.Silver;
                return s;
            }
            long Total(string who) => TreasuryStore.GetPersonalSilver(who) + OwedSilver(who) + Features.Marketplace.MarketplaceStore.HousePoolBalance();

            foreach (string phase in new[] { "row-open", "debited", "owed" })
            {
                Check($"Treasury restart: a withdrawal cut short after '{phase}' neither loses nor mints silver", () =>
                {
                    string who = Fresh("wd");
                    // A delivery is namespaced by the data-set identity, and the offline runner boots without one.
                    string hadIdentity = KmhServerIdentity.Id;
                    if (string.IsNullOrEmpty(hadIdentity)) KmhDataMeta.SetInstanceIdForTest("selftestsrv");
                    try
                    {
                        if (!TreasuryStore.DepositSilver(who, 5000, "selftest seed")) return (false, "seed");
                        long before = Total(who);
                        Features.Delivery.DeliveryStore.AtWithdrawPhaseForTest = p =>
                        {
                            if (p == phase) throw new OperationCanceledException("selftest: process died at " + p);
                        };
                        try { Features.Treasury.TreasuryHandler.WithdrawSilverToColony(who, 1000, out _); }
                        catch (OperationCanceledException) { }
                        finally { Features.Delivery.DeliveryStore.AtWithdrawPhaseForTest = null; }

                        Transactions.KmhTransactionRepository.RecoverOnBoot();
                        long after = Total(who);
                        long vault = TreasuryStore.GetPersonalSilver(who);
                        int rows = Features.Delivery.DeliveryStore.OwedFor(who).Count;
                        // Up to the debit the silver is back in the vault; once owed, it is owed exactly once.
                        bool shape = phase == "owed" ? vault == 4000 && rows == 1 : vault == 5000 && rows == 0;
                        bool ok = after == before && shape;
                        return (ok, ok ? $"total {before} before and after; vault {vault}, {rows} delivery owed"
                                       : $"total {before} -> {after} ({after - before:+#;-#;0}); vault {vault}; owed rows {rows}");
                    }
                    finally
                    {
                        if (string.IsNullOrEmpty(hadIdentity)) KmhDataMeta.SetInstanceIdForTest(hadIdentity);
                        Features.Delivery.DeliveryStore.AtWithdrawPhaseForTest = null;
                        Transactions.KmhTransactionRepository.AbortAllFor(who);
                        Features.Delivery.DeliveryStore.PurgeUser(who);
                        TreasuryStore.PurgeOwnerForTest(who);
                    }
                });
            }

            Check("Treasury: a withdrawal larger than one client delivery is refused before anything is taken", () =>
            {
                string who = Fresh("wdmax");
                int max = Features.Treasury.TreasuryHandler.MaxSilverPerWithdrawal;
                string hadIdentity = KmhServerIdentity.Id;
                if (string.IsNullOrEmpty(hadIdentity)) KmhDataMeta.SetInstanceIdForTest("selftestsrv");
                try
                {
                    if (!TreasuryStore.DepositSilver(who, max + 1000, "selftest seed")) return (false, "seed");
                    var over = Features.Treasury.TreasuryHandler.WithdrawSilverToColony(who, max + 1, out _);
                    bool untouched = TreasuryStore.GetPersonalSilver(who) == max + 1000 && Features.Delivery.DeliveryStore.OwedFor(who).Count == 0;
                    var at = Features.Treasury.TreasuryHandler.WithdrawSilverToColony(who, max, out Features.Delivery.OutboundDelivery d);
                    bool landed = at == Features.Treasury.TreasuryHandler.WithdrawOutcome.Delivered && d != null && d.Silver <= max;
                    // Item withdrawals over the per-withdrawal limit are refused whole, never shrunk to it; 0 means no limit.
                    bool items = true;
                    string snaps = "";
                    var hadCfg = Features.Economy.EconomyConfig.Current;
                    try
                    {
                        foreach (int limit in new[] { 5_000, 100, 0 })
                        {
                            var cfg = new Features.Economy.EconomyConfig();
                            cfg.Treasury.MaxItemDepositQtyPerTx = limit;
                            Features.Economy.EconomyConfig.ApplyForTest(cfg);
                            bool under = Features.Treasury.TreasuryHandler.ItemWithdrawRefusal(limit > 0 ? limit - 1 : 4_999) == null;
                            bool at2 = Features.Treasury.TreasuryHandler.ItemWithdrawRefusal(limit > 0 ? limit : 5_000) == null;
                            string why = Features.Treasury.TreasuryHandler.ItemWithdrawRefusal(limit > 0 ? limit + 1 : 5_001);
                            bool overOk = limit > 0 ? why != null && why.Contains($"({limit})") : why == null;
                            items &= under && at2 && overOk && Features.Treasury.TreasuryHandler.ItemWithdrawLimit() == limit;
                            // Clients cap their pickers from the snapshots, so both vaults must carry the live limit.
                            int own = Features.Treasury.TreasuryStore.GetSnapshotFor(who)?.MaxItemWithdrawQty ?? -1;
                            int guild = Features.Guilds.GuildStore.CopyForTest(new Features.Guilds.Dto.GuildSnapshot { Name = "kmh-selftest-limit" }).MaxItemWithdrawQty;
                            items &= own == limit && guild == limit;
                            snaps += $" {limit}:{own}/{guild}";
                        }
                    }
                    finally { Features.Economy.EconomyConfig.ApplyForTest(hadCfg); }
                    bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Treasury.TreasuryHandler", "OnWithdrawItem").Contains("ItemWithdrawRefusal")
                              && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Guilds.GuildStore", "WithdrawItemFromGuild").Contains("ItemWithdrawRefusal");
                    bool ok = over == Features.Treasury.TreasuryHandler.WithdrawOutcome.TooLarge && untouched && landed && items && wired;
                    return (ok, $"over={over} untouched={untouched} atMax={at} owed={d?.Silver} itemCap={items} itemPathsCapped={wired} snapshots{snaps}");
                }
                finally
                {
                    if (string.IsNullOrEmpty(hadIdentity)) KmhDataMeta.SetInstanceIdForTest(hadIdentity);
                    Transactions.KmhTransactionRepository.AbortAllFor(who);
                    Features.Delivery.DeliveryStore.PurgeUser(who);
                    TreasuryStore.PurgeOwnerForTest(who);
                }
            });
        }

        // A donation confirm whose save fails must restore both sides, or the guild keeps a credit that can pay twice.
        private static void DonationRollback(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Treasury: a donation whose confirm cannot be saved leaves both vaults as they were, then lands once", () =>
            {
                string donor = Fresh("dn");
                string guild = "selftest guild " + Guid.NewGuid().ToString("N").Substring(0, 6);
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(donor, guild, out string gwhy)) return (false, "guild: " + gwhy);
                    if (!TreasuryStore.DepositSilver(donor, 10000, "selftest seed")) return (false, "seed donor");
                    string txn = Guid.NewGuid().ToString("N");
                    if (!TreasuryStore.BeginPendingGuildDonation(donor, guild, 4000, txn, out string why)) return (false, "begin: " + why);
                    long guildBefore = TreasuryStore.GetGuildSilver(guild);

                    int failed;
                    using (JsonFileStore.FailWritesForTest(path => KmhDataPaths.IsTreasuryStorePath(path) ? "injected: disk full" : null))
                        failed = TreasuryStore.ConfirmDeposits(donor, new[] { txn });
                    JsonFileStore.ClearFailureStateForTest();
                    long guildAfterFail = TreasuryStore.GetGuildSilver(guild);
                    bool stillPending = TreasuryStore.GetSnapshotFor(donor)?.PendingDeposits?.Exists(d => d.TxnId == txn) == true;

                    int ok1 = TreasuryStore.ConfirmDeposits(donor, new[] { txn });
                    int ok2 = TreasuryStore.ConfirmDeposits(donor, new[] { txn });
                    long guildFinal = TreasuryStore.GetGuildSilver(guild);
                    long donorFinal = TreasuryStore.GetPersonalSilver(donor);

                    bool ok = failed == 0 && guildAfterFail == guildBefore && stillPending
                           && ok1 == 1 && ok2 == 0 && guildFinal == guildBefore + 4000 && donorFinal == 6000;
                    return (ok, ok ? "refused and rolled back on both sides; the retry credits 4000 once"
                                   : $"failedCommit={failed} guild {guildBefore}->{guildAfterFail}->{guildFinal} pending={stillPending} "
                                     + $"retry={ok1}/{ok2} donor={donorFinal}");
                }
                finally
                {
                    GuildStore.Leave(donor, out _);
                    TreasuryStore.ClearGuildVault(guild);
                    TreasuryStore.PurgeOwnerForTest(donor);
                }
            });
        }

        // A pending client deposit planted under the next Connected op id would make the withdrawal skip its local
        // debit while Global still credits the account.
        private static void TxnNamespace(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Treasury: a client cannot plant a server-shaped id as a pending deposit", () =>
            {
                string who = Fresh("tx");
                try
                {
                    var planted = new List<string>();
                    foreach (string id in new[] { "d89d16b84a25498198b9ad22f53b20ae:t20", "638100000000000000-7:w", "638100000000000000-7:cp",
                                                  "mail:12:claim:bob", "sale-1:house", "has space", "", new string('a', 65) })
                        if (TreasuryStore.BeginPendingDeposit(who, new Features.Treasury.Dto.PendingDeposit
                            { TxnId = id, Kind = Features.Treasury.Dto.PendingDeposit.KindSilver, Silver = 1 }))
                            planted.Add(id.Length > 40 ? id.Substring(0, 40) + "..." : id);
                    bool guidOk = TreasuryStore.BeginPendingDeposit(who, new Features.Treasury.Dto.PendingDeposit
                        { TxnId = Guid.NewGuid().ToString("N"), Kind = Features.Treasury.Dto.PendingDeposit.KindSilver, Silver = 1 });
                    bool ok = planted.Count == 0 && guidOk;
                    return (ok, ok ? "8 server or malformed shapes refused; a real client id still opens"
                                   : $"guid={guidOk} planted=[{string.Join(", ", planted)}]");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });

            Check("Treasury: a pending client deposit never counts as a server step having run", () =>
            {
                string who = Fresh("tx");
                try
                {
                    if (!TreasuryStore.DepositSilver(who, 1000, "selftest seed")) return (false, "seed");
                    string id = Guid.NewGuid().ToString("N");
                    if (!TreasuryStore.BeginPendingDeposit(who, new Features.Treasury.Dto.PendingDeposit
                        { TxnId = id, Kind = Features.Treasury.Dto.PendingDeposit.KindSilver, Silver = 1 })) return (false, "plant");
                    bool took = TreasuryStore.WithdrawSilverForTxn(who, 100, id, "selftest take");
                    long left = TreasuryStore.GetPersonalSilver(who);
                    bool ok = took && left == 900;
                    return (ok, ok ? "the take debited 100 despite a pending deposit under the same id"
                                   : $"took={took} balance={left} - A PENDING DEPOSIT SKIPPED A REAL DEBIT");
                }
                finally { TreasuryStore.PurgeOwnerForTest(who); }
            });
        }

        // Treating a non-Bounty submit as a delivery of nothing would pay a Custom quest's bounty with no review.
        private static void QuestSubmitKinds(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            void Clean(params string[] users)
            {
                foreach (string u in users) { Features.Quests.QuestStore.PurgePoster(u); TreasuryStore.PurgeOwnerForTest(u); }
            }

            Check("Quests: only a delivery completes on submit; verified and reviewed kinds pay nothing", () =>
            {
                var paid = new List<string>();
                foreach (string kind in new[] { "escort", "defend", "hunt", "build", "custom" })
                {
                    string poster = Fresh("qp"), claimer = Fresh("qc");
                    try
                    {
                        if (!TreasuryStore.DepositSilver(poster, 5000, "selftest seed")) return (false, "seed poster");
                        // Each drafted as the stock post dialog would, so validation passes and only Submit is on trial.
                        var draft = new Features.Quests.Dto.QuestEntry
                        {
                            Kind = kind, Title = "selftest " + kind, Description = "selftest: a quest a stock client would post", BountySilver = 5000,
                            EscortPickupTile = 10, EscortDropoffTile = 20,
                            DefendColonyTile = 30, DefendDurationGameTicks = 60_000,
                            HuntTargetKind = Features.Quests.Dto.QuestEntry.HuntAnimalSpecies, HuntTargetDefName = "Muffalo",
                            BuildAtTile = 40, BuildStructureDefName = "Wall",
                        };
                        long id = Features.Quests.QuestStore.PostDraft(poster, draft, 24, out string why);
                        if (id == 0) return (false, $"post {kind}: {why}");
                        if (!Features.Quests.QuestStore.Claim(claimer, id)) return (false, $"claim {kind} failed");
                        bool submitted = Features.Quests.QuestStore.Submit(claimer, id, out _);
                        long got = TreasuryStore.GetPersonalSilver(claimer);
                        if (submitted || got != 0) paid.Add($"{kind}: submitted={submitted} paid={got}");
                    }
                    finally { Clean(poster, claimer); }
                }
                return (paid.Count == 0, paid.Count == 0 ? "5 kinds refused, nothing paid"
                                                          : "PAID ON SUBMIT: " + string.Join("; ", paid));
            });

            // The kind gate alone: a crafted Custom quest carrying a real delivery target passes every other check.
            Check("Quests: a reviewed quest with a delivery target smuggled in still does not complete on submit", () =>
            {
                string poster = Fresh("qp"), claimer = Fresh("qc");
                try
                {
                    if (!TreasuryStore.DepositSilver(poster, 5000, "selftest seed")) return (false, "seed poster");
                    if (!TreasuryStore.DepositItem(claimer, "Steel", 1, "selftest seed")) return (false, "seed claimer");
                    long id = Features.Quests.QuestStore.PostDraft(poster, new Features.Quests.Dto.QuestEntry
                    {
                        Kind = Features.Quests.Dto.QuestEntry.KindCustom, Title = "selftest custom",
                        Description = "selftest: a quest a stock client would post", BountySilver = 5000,
                        TargetItemDefName = "Steel", TargetItemQty = 1,
                    }, 24, out string why);
                    if (id == 0) return (false, "post: " + why);
                    if (!Features.Quests.QuestStore.Claim(claimer, id)) return (false, "claim failed");
                    bool submitted = Features.Quests.QuestStore.Submit(claimer, id, out _);
                    long got = TreasuryStore.GetPersonalSilver(claimer);
                    bool ok = !submitted && got == 0;
                    return (ok, ok ? "refused; one steel does not buy a 5000 bounty" : $"submitted={submitted} paid={got}");
                }
                finally { Clean(poster, claimer); }
            });

            // The zero-requirement guard alone: a delivery row whose target is empty, as an older save may hold.
            Check("Quests: a delivery of nothing never counts as delivered", () =>
            {
                string poster = Fresh("qp"), claimer = Fresh("qc");
                try
                {
                    if (!TreasuryStore.DepositSilver(poster, 800, "selftest seed")) return (false, "seed poster");
                    long id = Features.Quests.QuestStore.PostDraft(poster, new Features.Quests.Dto.QuestEntry
                    {
                        Kind = Features.Quests.Dto.QuestEntry.KindDeliverItem, Title = "selftest delivery",
                        Description = "selftest", BountySilver = 800, TargetItemDefName = "Steel", TargetItemQty = 5,
                    }, 24, out string why);
                    if (id == 0) return (false, "post: " + why);
                    if (!Features.Quests.QuestStore.Claim(claimer, id)) return (false, "claim failed");
                    if (!Features.Quests.QuestStore.ClearTargetForTest(id)) return (false, "seam");
                    bool submitted = Features.Quests.QuestStore.Submit(claimer, id, out _);
                    long got = TreasuryStore.GetPersonalSilver(claimer);
                    bool ok = !submitted && got == 0;
                    return (ok, ok ? "refused, nothing paid" : $"submitted={submitted} paid={got}");
                }
                finally { Clean(poster, claimer); }
            });

            Check("Quests: a guild-only quest cannot be claimed from outside the guild by guessing its id", () =>
            {
                string poster = Fresh("qp"), member = Fresh("qm"), outsider = Fresh("qo");
                string guild = "selftest guild " + Guid.NewGuid().ToString("N").Substring(0, 6);
                try
                {
                    if (!TreasuryStore.DepositSilver(poster, 300, "selftest seed")) return (false, "seed poster");
                    long id = Features.Quests.QuestStore.PostDraft(poster, new Features.Quests.Dto.QuestEntry
                    {
                        Kind = Features.Quests.Dto.QuestEntry.KindBounty, Title = "selftest", Description = "selftest", BountySilver = 300,
                    }, 24, out string why);
                    if (id == 0) return (false, "post: " + why);
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(member, guild, out string gwhy)) return (false, "guild: " + gwhy);
                    if (!Features.Quests.QuestStore.MakeGuildOnlyForTest(id, guild)) return (false, "seam");
                    bool outsiderClaimed = Features.Quests.QuestStore.Claim(outsider, id);
                    bool memberClaimed = !outsiderClaimed && Features.Quests.QuestStore.Claim(member, id);
                    bool ok = !outsiderClaimed && memberClaimed;
                    return (ok, $"outsider={outsiderClaimed} member={memberClaimed}");
                }
                finally { GuildStore.Leave(member, out _); Clean(poster, member, outsider); }
            });
        }

        private static void GuildOnlyBoards(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            const string GO = Features.Guilds.GuildVisibility.GuildOnly;
            int SteelOf(string u)
            {
                int n = 0;
                var snap = TreasuryStore.GetSnapshotFor(u);
                if (snap?.Items != null)
                    foreach (KeyValuePair<string, int> kv in snap.Items)
                        if (Util.ItemKey.Matches(kv.Key, "Steel", "", 0)) n += kv.Value;
                return n;
            }

            Check("Boards: a guild-only post reaches the poster's guild and allies, and nobody else, on every board; its poster always sees it", () =>
            {
                string seller = Fresh("gos"), mate = Fresh("gom"), ally = Fresh("goa"), outsider = Fresh("goo");
                string guild = "Only " + Guid.NewGuid().ToString("N").Substring(0, 6), other = "Allied " + Guid.NewGuid().ToString("N").Substring(0, 6);
                long listing = 0;
                string announced = null;
                Action<KMH.Sdk.Server.Events.MarketplaceBuyEvent> heard = e => { if (e.ListingId == listing) announced = e.Visibility; };
                Extensibility.KmhEventBus.Instance.MarketplaceBuy += heard;
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(seller, guild, out string why)) return (false, "seed: " + why);
                    GuildStore.SetOpenJoin(seller, true, out _);
                    if (!GuildStore.JoinGuild(mate, guild, out why)) return (false, "join: " + why);
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(ally, other, out why)) return (false, "seed ally: " + why);
                    if (!GuildStore.SetRelationship(seller, other, Features.Guilds.Dto.GuildSnapshot.RelationAlliedRequested)
                        || !GuildStore.SetRelationship(ally, guild, Features.Guilds.Dto.GuildSnapshot.RelationAllied)) return (false, "alliance");
                    foreach (string u in new[] { seller, mate, outsider })
                        if (!TreasuryStore.DepositSilver(u, 5000, "selftest seed")) return (false, "seed silver");
                    if (!TreasuryStore.DepositItem(seller, "Steel", 20, "selftest seed")) return (false, "seed steel");

                    listing = Features.Marketplace.MarketplaceStore.Post(seller, "Steel", 5, 10, GO, 0, out string lwhy);
                    var auction = Features.Auctions.AuctionStore.Post(seller, "Steel", "", 0, 5, 10, 1, 0, 24, GO);
                    var want = Features.WantBoard.WantStore.Post(seller, "Plasteel", 2, 10, 24, GO);
                    long quest = Features.Quests.QuestStore.PostDraft(seller, new Features.Quests.Dto.QuestEntry
                        { Kind = Features.Quests.Dto.QuestEntry.KindBounty, Title = "selftest", Description = "selftest", BountySilver = 50, Visibility = GO }, 24, out string qwhy);
                    if (listing == 0 || auction.id == 0 || want.id == 0 || quest == 0)
                        return (false, $"post: listing={lwhy} auction={auction.reason} want={want.reason} quest={qwhy}");

                    string Sees(string u) =>
                        (Features.Marketplace.MarketplaceStore.BuildSnapshot(u).Listings.Exists(l => l.Id == listing) ? "L" : "")
                      + (Features.Auctions.AuctionStore.BuildSnapshot(u).Auctions.Exists(a => a.Id == auction.id) ? "A" : "")
                      + (Features.WantBoard.WantStore.BuildSnapshot(u).Wants.Exists(w => w.Id == want.id) ? "W" : "")
                      + (Features.Quests.QuestStore.BuildSnapshot(u).Quests.Exists(q => q.Id == quest) ? "Q" : "");
                    string m = Sees(mate), a = Sees(ally), o = Sees(outsider);
                    bool outsiderActed = Features.Marketplace.MarketplaceStore.Buy(outsider, listing, 1, out _)
                                      | Features.Auctions.AuctionStore.Bid(outsider, auction.id, 10).Ok
                                      | Features.Quests.QuestStore.Claim(outsider, quest);
                    bool mateActed = Features.Marketplace.MarketplaceStore.Buy(mate, listing, 1, out _)
                                   & Features.Auctions.AuctionStore.Bid(mate, auction.id, 10).Ok
                                   & Features.Quests.QuestStore.Claim(mate, quest);
                    // Out of the guild, only the shared own-post rule keeps each board's post in the poster's view.
                    long held = quest;
                    if (!TreasuryStore.DepositItem(mate, "Steel", 20, "selftest seed")) return (false, "seed mate steel");
                    listing = Features.Marketplace.MarketplaceStore.Post(mate, "Steel", 5, 10, GO, 0, out lwhy);
                    auction = Features.Auctions.AuctionStore.Post(mate, "Steel", "", 0, 5, 10, 1, 0, 24, GO);
                    want = Features.WantBoard.WantStore.Post(mate, "Plasteel", 1, 10, 24, GO);
                    quest = Features.Quests.QuestStore.PostDraft(mate, new Features.Quests.Dto.QuestEntry
                        { Kind = Features.Quests.Dto.QuestEntry.KindBounty, Title = "selftest", Description = "selftest", BountySilver = 50, Visibility = GO }, 24, out qwhy);
                    string own = GuildStore.Leave(mate, out _) ? Sees(mate) : "(could not leave)";
                    // A quest they hold stays on their board, built for them alone, or they could never hand it in.
                    bool stillHeld = Features.Quests.QuestStore.BuildSnapshot(mate).Quests.Exists(q => q.Id == held)
                                  && Features.Guilds.GuildVisibility.SnapshotShareKey(mate, Features.Quests.QuestStore.ViewersBuiltAlone()) == null
                                  && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Quests.QuestHandler", "BroadcastSnapshot").Contains("ViewersBuiltAlone");
                    bool ok = m == "LAWQ" && a == "LAWQ" && o == "" && !outsiderActed && mateActed && announced == GO && own == "LAWQ" && stillHeld;
                    return (ok, $"mate sees '{m}', ally sees '{a}', outsider sees '{o}'; outsiderActed={outsiderActed} "
                              + $"mateActed={mateActed} buyEventVisibility={announced ?? "(none)"} ownAfterLeaving='{own}' heldAfterLeaving={stillHeld} ({lwhy} {auction.reason} {want.reason} {qwhy})");
                }
                finally
                {
                    Extensibility.KmhEventBus.Instance.MarketplaceBuy -= heard;
                    foreach (string u in new[] { seller, mate })
                    {
                        Features.Quests.QuestStore.PurgePoster(u);
                        Features.Auctions.AuctionStore.PurgeUser(u);
                        Features.WantBoard.WantStore.PurgeBuyer(u);
                        Features.Marketplace.MarketplaceStore.PurgeSeller(u);
                    }
                    foreach (string u in new[] { mate, seller, ally }) GuildStore.Leave(u, out _);
                    foreach (string u in new[] { seller, mate, ally, outsider }) TreasuryStore.PurgeOwnerForTest(u);
                }
            });

            Check("Marketplace: refreshes share one frame until a save, an announcement, a reach change or the age cap; a guild-only seller builds alone; kept frames are capped", () =>
            {
                string seller = Fresh("kps"), mate = Fresh("kpm"), mate2 = Fresh("kpn"), ally = Fresh("kpa"), outsider = Fresh("kpo");
                int maxKept = Features.Marketplace.MarketplaceHandler.MaxKept;
                string guild = "Kept " + Guid.NewGuid().ToString("N").Substring(0, 6), other = "KeptAlly " + Guid.NewGuid().ToString("N").Substring(0, 6);
                try
                {
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(seller, guild, out string why)) return (false, "seed: " + why);
                    GuildStore.SetOpenJoin(seller, true, out _);
                    if (!GuildStore.JoinGuild(mate, guild, out why) || !GuildStore.JoinGuild(mate2, guild, out why)) return (false, "join: " + why);
                    if (!GuildStore.CreateGuildAndJoinAsAdmin(ally, other, out why)) return (false, "seed ally: " + why);
                    if (!TreasuryStore.DepositItem(seller, "Steel", 20, "selftest seed")) return (false, "seed steel");
                    long listing = Features.Marketplace.MarketplaceStore.Post(seller, "Steel", 5, 10, GO, 0, out string lwhy);
                    if (listing == 0) return (false, "post: " + lwhy);
                    bool Shows(SubProtocol.KmhRouter.SharedReply rep)
                        => rep != null && ((Features.Marketplace.Dto.MarketplaceSnapshot)rep.Data).Listings.Exists(l => l.Id == listing);
                    SubProtocol.KmhRouter.SharedReply Ask(string u, long at) => Features.Marketplace.MarketplaceHandler.KeptReply(u, at);

                    long now = DateTime.UtcNow.Ticks;
                    var a = Ask(mate, now);
                    bool shared = Shows(a) && ReferenceEquals(a, Ask(mate2, now + 1));
                    bool sellerAlone = Ask(seller, now) == null;

                    // An alliance writes the guild file, never the marketplace's, yet it widens who sees the post.
                    var allyBefore = Ask(ally, now);
                    if (!GuildStore.SetRelationship(seller, other, Features.Guilds.Dto.GuildSnapshot.RelationAlliedRequested)
                        || !GuildStore.SetRelationship(ally, guild, Features.Guilds.Dto.GuildSnapshot.RelationAllied)) return (false, "alliance");
                    var allyAfter = Ask(ally, now + 2);
                    bool alliance = allyBefore != null && !Shows(allyBefore) && Shows(allyAfter) && !ReferenceEquals(allyBefore, allyAfter);

                    var b = Ask(mate, now + 3);
                    Features.Marketplace.MarketplaceStore.SaveToDisk();
                    var c = Ask(mate, now + 4);
                    Features.Marketplace.MarketplaceHandler.BroadcastSnapshot();
                    var d = Ask(mate, now + 5);
                    bool changes = !ReferenceEquals(b, c) && !ReferenceEquals(c, d);
                    long cap = Features.Marketplace.MarketplaceHandler.KeptFor.Ticks;
                    bool aged = ReferenceEquals(Ask(mate, now + 5 + cap - 1), d) && !ReferenceEquals(Ask(mate, now + 5 + cap), d);

                    // Three guilds' views under a cap of two: the oldest frame goes; a later ask drops every aged one.
                    Features.Marketplace.MarketplaceHandler.MaxKept = 2;
                    long t = now + 10 * cap;
                    var first = Ask(mate, t);
                    Ask(ally, t + 1);
                    Ask(outsider, t + 2);
                    int held = Features.Marketplace.MarketplaceHandler.KeptCount;
                    bool oldestWent = !ReferenceEquals(Ask(mate, t + 3), first);
                    Ask(outsider, t + 3 + cap);
                    int afterAging = Features.Marketplace.MarketplaceHandler.KeptCount;
                    bool capped = held == 2 && oldestWent && afterAging == 1;

                    bool ok = shared && sellerAlone && alliance && changes && aged && capped;
                    return (ok, $"shared={shared} sellerAlone={sellerAlone} alliance={alliance} saveOrAnnounceRebuilds={changes} ageCap={aged} "
                              + $"keptUnderCapOf2={held} oldestEvicted={oldestWent} keptAfterAging={afterAging}");
                }
                finally
                {
                    Features.Marketplace.MarketplaceHandler.MaxKept = maxKept;
                    Features.Marketplace.MarketplaceStore.PurgeSeller(seller);
                    foreach (string u in new[] { mate, mate2, seller, ally }) GuildStore.Leave(u, out _);
                    foreach (string u in new[] { seller, mate, mate2, ally, outsider }) TreasuryStore.PurgeOwnerForTest(u);
                }
            });

            Check("Boards: a guild-only post from a player in no guild is refused before anything is taken", () =>
            {
                string solo = Fresh("gon");
                try
                {
                    if (!TreasuryStore.DepositSilver(solo, 1000, "selftest seed") || !TreasuryStore.DepositItem(solo, "Steel", 10, "selftest seed"))
                        return (false, "seed");
                    long listing = Features.Marketplace.MarketplaceStore.Post(solo, "Steel", 5, 10, GO, 0, out string lwhy);
                    var auction = Features.Auctions.AuctionStore.Post(solo, "Steel", "", 0, 5, 10, 1, 0, 24, GO);
                    var want = Features.WantBoard.WantStore.Post(solo, "Plasteel", 2, 10, 24, GO);
                    long quest = Features.Quests.QuestStore.PostDraft(solo, new Features.Quests.Dto.QuestEntry
                        { Kind = Features.Quests.Dto.QuestEntry.KindBounty, Title = "selftest", Description = "selftest", BountySilver = 50, Visibility = GO }, 24, out string qwhy);
                    string no = Features.Guilds.GuildVisibility.NoGuildRefusal;
                    bool refused = listing == 0 && auction.id == 0 && want.id == 0 && quest == 0
                                && lwhy == no && auction.reason == no && want.reason == no && qwhy == no;
                    long silver = TreasuryStore.GetPersonalSilver(solo);
                    int steel = SteelOf(solo);
                    bool ok = refused && silver == 1000 && steel == 10;
                    return (ok, $"listing={listing} auction={auction.id} want={want.id} quest={quest} reasons=[{lwhy} | {auction.reason} | {want.reason} | {qwhy}] silver={silver} steel={steel}");
                }
                finally
                {
                    Features.Quests.QuestStore.PurgePoster(solo);
                    Features.Auctions.AuctionStore.PurgeUser(solo);
                    Features.WantBoard.WantStore.PurgeBuyer(solo);
                    Features.Marketplace.MarketplaceStore.PurgeSeller(solo);
                    TreasuryStore.PurgeOwnerForTest(solo);
                }
            });

            Check("Discord: a guild-only sale or quest completion is never told in a server-wide channel", () =>
            {
                bool rule = !Features.Discord.DiscordEventPublisher.Announces(GO) && Features.Discord.DiscordEventPublisher.Announces("public")
                         && Features.Discord.DiscordEventPublisher.Announces(null);
                const string Pub = "KMHServerAddon.Features.Discord.DiscordEventPublisher", Quests = "KMHServerAddon.Features.Quests.QuestStore";
                bool buy = KmhIlReader.CallsMadeBy(Pub, "OnMarketplaceBuy").Contains("Announces");
                bool done = KmhIlReader.CallsMadeBy(Pub, "OnQuestApproved").Contains("Announces");
                bool raised = KmhIlReader.CallsMadeBy(Quests, "Approve").Contains("set_Visibility")
                           && KmhIlReader.CallsMadeBy(Quests, "Review").Contains("set_Visibility");
                bool ok = rule && buy && done && raised;
                return (ok, $"rule={rule} buyChecked={buy} questChecked={done} questEventsCarryVisibility={raised}");
            });
        }

        // RWT keeps "Name " and "Name" apart; trimming the session name would give a padded account owner rights.
        private static void PaddedOwnerName(Action<string, Func<(bool, string)>> Check)
        {
            Check("Staff: a padded or disguised account is not the owner it imitates", () =>
            {
                var owners = new List<string> { "Knappe", "  SpacedInConfig  " };
                bool real   = Features.Identity.StaffRegistry.Contains(owners, "Knappe")
                           && Features.Identity.StaffRegistry.Contains(owners, "knappe")
                           && Features.Identity.StaffRegistry.Contains(owners, "SpacedInConfig");
                var passed = new List<string>();
                // Built from code points, so no editor or tool can quietly turn the disguise into the plain name.
                string zw = ((char)0x200B).ToString(), bomc = ((char)0xFEFF).ToString();
                foreach (string fake in new[] { "Knappe ", " Knappe", "Knappe" + (char)9, "Knappe" + zw, bomc + "Knappe", "Knappe" + (char)10 })
                    if (Features.Identity.StaffRegistry.Contains(owners, fake)) passed.Add(((int)fake[fake.Length - 1]).ToString());
                var cfg = new Features.Identity.StaffConfig { Owners = owners };
                bool noRole = Features.Identity.StaffRegistry.Resolve("Knappe ", cfg, false) == Features.Identity.StaffRoles.None;
                bool ok = real && passed.Count == 0 && noRole;
                return (ok, ok ? "the real name matches in any case; 6 disguises match nothing"
                               : $"real={real} noRole={noRole} passed=[{string.Join(", ", passed)}]");
            });

            Check("Staff: a console settings grant opens for one exact account, not its padded twin", () =>
            {
                Features.Admin.ConfigEditorGrant.ResetForTest();
                try
                {
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    Features.Admin.ConfigEditorGrant.Open("Knappe", TimeSpan.FromMinutes(5), "selftest", now);
                    bool real = Features.Admin.ConfigEditorGrant.Allows("Knappe", now);
                    bool twin = Features.Admin.ConfigEditorGrant.Allows("Knappe ", now)
                             || Features.Admin.ConfigEditorGrant.Allows(" Knappe", now)
                             || Features.Admin.ConfigEditorGrant.Allows("Knappe" + (char)0x200B, now);
                    return (real && !twin, $"real={real} twin={twin}");
                }
                finally { Features.Admin.ConfigEditorGrant.ResetForTest(); }
            });
        }

        // A guild named "_personal:<victim>" would address the victim's vault, and Leave would move it to the attacker.
        private static void GuildNameCollision(Action<string, Func<(bool, string)>> Check, Func<string, string> Fresh)
        {
            Check("Guild names: a guild cannot be named like a personal vault, in any spelling", () =>
            {
                string attacker = Fresh("gatk"), victim = Fresh("gvic");
                var made = new List<string>();
                foreach (string name in new[]
                {
                    TreasuryStore.PersonalKeyFor(victim),
                    "_PERSONAL:" + victim.ToUpperInvariant(),
                    "  _personal:" + victim,
                    "_anything",
                    "Iron:Ledger",
                    "Iron\u0000Ledger",
                })
                {
                    if (GuildStore.CreateGuildAndJoinAsAdmin(attacker, name, out _)) { made.Add(name); GuildStore.Leave(attacker, out _); }
                    if (GuildStore.CreateGuild(name)) made.Add("(sdk) " + name);
                }
                return (made.Count == 0, made.Count == 0 ? "6 shapes refused on both creation paths"
                                                          : "CREATED: " + string.Join(" | ", made));
            });

            Check("Guild names: the exploit end to end leaves the victim's vault where it was", () =>
            {
                string attacker = Fresh("gatk"), victim = Fresh("gvic");
                try
                {
                    if (!TreasuryStore.DepositSilver(victim, 5000, "selftest seed")) return (false, "could not seed the victim");
                    GuildStore.CreateGuildAndJoinAsAdmin(attacker, TreasuryStore.PersonalKeyFor(victim), out _);
                    GuildStore.Leave(attacker, out _);
                    long victimAfter = TreasuryStore.GetPersonalSilver(victim);
                    long attackerAfter = TreasuryStore.GetPersonalSilver(attacker);
                    bool ok = victimAfter == 5000 && attackerAfter == 0;
                    return (ok, ok ? "victim 5000, attacker 0"
                                   : $"victim {victimAfter}, attacker {attackerAfter} - A PERSONAL VAULT WAS DRAINED THROUGH A GUILD NAME");
                }
                finally { TreasuryStore.ResetPersonal(victim); TreasuryStore.ResetPersonal(attacker); }
            });

            // Defence in depth: a legacy colliding guild or a caller that skips the store still cannot reach it.
            Check("Treasury: no guild call reaches a personal vault, whatever the caller", () =>
            {
                string victim = Fresh("gvic"), thief = Fresh("gatk");
                try
                {
                    if (!TreasuryStore.DepositSilver(victim, 5000, "selftest seed")) return (false, "could not seed the victim");
                    var reached = new List<string>();
                    foreach (string key in new[] { TreasuryStore.PersonalKeyFor(victim), "_PERSONAL:" + victim.ToUpperInvariant() })
                    {
                        if (TreasuryStore.GetGuildSilver(key) != 0) reached.Add("read");
                        if (TreasuryStore.WithdrawGuildSilver(key, 100, thief, "selftest")) reached.Add("withdraw");
                        if (TreasuryStore.WithdrawGuildSilverOnce(key, "m-" + Guid.NewGuid().ToString("N"), 100, thief, "selftest")) reached.Add("withdraw-once");
                        if (TreasuryStore.DepositGuildSilver(key, 100, thief, "selftest")) reached.Add("deposit");
                        if (TreasuryStore.DepositGuildItem(key, "Steel", 1, "selftest")) reached.Add("deposit-item");
                        if (TreasuryStore.MoveGuildVaultToPersonal(key, thief) != 0) reached.Add("move");
                        if (TreasuryStore.ClearGuildVault(key) >= 0) reached.Add("clear");
                        if (TreasuryStore.BeginPendingGuildDonation(thief, key, 100, "t-" + Guid.NewGuid().ToString("N"), out _)) reached.Add("donation");
                    }
                    long left = TreasuryStore.GetPersonalSilver(victim);
                    bool ok = reached.Count == 0 && left == 5000;
                    return (ok, ok ? "all eight refused on both spellings, victim still 5000"
                                   : $"reached: {string.Join(", ", reached)}; victim {left}");
                }
                finally { TreasuryStore.ResetPersonal(victim); TreasuryStore.ResetPersonal(thief); }
            });

            Check("Guild names: ordinary names still work, and an old colliding one is recognised at load", () =>
            {
                bool plain = GuildNames.TryNormalize("  Iron Ledger ", out string n1, out _) && n1 == "Iron Ledger"
                          && GuildNames.TryNormalize("The Cartographers' Guild", out _, out _)
                          && GuildNames.TryNormalize("Ørnulf's Kin", out _, out _);
                bool collide = GuildNames.CollidesWithPersonalKey("_personal:alice")
                            && GuildNames.CollidesWithPersonalKey(" _Personal:Alice")
                            && !GuildNames.CollidesWithPersonalKey("Iron Ledger");
                return (plain && collide, $"plain={plain} collide={collide}");
            });

            // Federation shows a guild's name on other servers' clients, which parse rich text.
            Check("Guild names: markup is refused where a guild is made", () =>
            {
                string creator = "kmh-st-markup-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var made = new List<string>();
                try
                {
                    foreach (string name in new[] { "<b>Iron</b>", "Iron <color=red>Pact", "Iron > Ledger" })
                    {
                        if (GuildStore.CreateGuildAndJoinAsAdmin(creator, name, out _)) made.Add(name);
                        if (GuildStore.GuildExists(name)) { if (!made.Contains(name)) made.Add(name); GuildStore.Leave(creator, out _); }
                    }
                    bool plain = GuildStore.CreateGuildAndJoinAsAdmin(creator, "Iron Pact " + creator.Substring(14), out string why);
                    return (made.Count == 0 && plain, made.Count == 0 ? $"all three refused; a plain name works ({why ?? "ok"})"
                                                                        : "MADE: " + string.Join(", ", made));
                }
                finally { GuildStore.Leave(creator, out _); }
            });
        }
    }
}
