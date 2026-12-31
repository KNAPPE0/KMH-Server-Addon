using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using KMHServerAddon.Features.Simulation;
using KMHServerAddon.SubProtocol.Patches;

namespace KMHServerAddon.Maintenance
{
    internal static class KmhRwtLoginGuardSelfTest
    {
        private static bool SkipRwtPrint() => false;
        // RWT moved its file types into RTShared.Files.Default after 26.10.15.1.
        private static Type RwtFile(string name) => HarmonyLib.AccessTools.TypeByName("RTShared.Files.Default." + name) ?? HarmonyLib.AccessTools.TypeByName("RTShared.Files." + name);

        private sealed class SyncPacket { public int ToTile { get; set; } }

        public static List<(string, bool, string)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe) => Diagnostics.KmhSelfTestResult.Check(r, name, probe);

            Check("Connections: a connection that never logged in is passed over by the relay to all but the sender, the lookup by name and the login's old-session check, rather than dropping whoever asked", () =>
            {
                var h = new HarmonyLib.Harmony("kmh.selftest.unlogged-peers");
                ServerClient Fake(string name)
                {
                    var c = new ServerClient(null, null, createListener: false);
                    if (name == null) return c;
                    var u = new UserFile { Username = name };
                    // RWT 26.12.31.1 tells two sessions of one player by the hash.
                    HarmonyLib.Traverse.Create(u).Property("Hash").SetValue("H" + name);
                    c.GetData<UserFile>(u);
                    return c;
                }
                ServerClient sender = Fake("selftest_relay_a"), peer = Fake("selftest_relay_b"), scanner = Fake(null);
                try
                {
                    // Boot's PatchAll takes only annotated classes; then RWT's own methods, which unpatched throw on the scanner.
                    bool atBoot = HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(Patch_ServerNetwork_SkipUnloggedPeers));
                    h.CreateClassProcessor(typeof(Patch_ServerNetwork_SkipUnloggedPeers)).Patch();
                    foreach (ServerClient c in new[] { sender, peer, scanner }) Network.ServerClients.TryAdd(c, -1);
                    MethodBase list = Patch_ServerNetwork_SkipUnloggedPeers.Target();
                    var relayed = (ServerClient[])list.Invoke(null, new object[] { sender });
                    var everyone = (ServerClient[])list.Invoke(null, new object[] { null });
                    MethodBase byName = HarmonyLib.AccessTools.Method(list.DeclaringType, "GetConnectedClientFromUsername");
                    object found = byName.Invoke(null, new object[] { "selftest_relay_b" }), offline = byName.Invoke(null, new object[] { "selftest_relay_offline" });
#if RWT_RT
                    HarmonyLib.AccessTools.Method(typeof(PM_Login), "RemoveOldClientSessions").Invoke(null, new object[] { sender });
#endif
                    bool ok = atBoot && relayed.Contains(peer) && !relayed.Contains(sender) && !relayed.Contains(scanner)
                           && everyone.Contains(sender) && everyone.Contains(peer) && !everyone.Contains(scanner)
                           && ReferenceEquals(found, peer) && offline == null;
                    return (ok, $"applied at boot={atBoot}; relayed to {relayed.Length} (unlogged={relayed.Contains(scanner)}); listed {everyone.Length} (unlogged={everyone.Contains(scanner)}); "
                              + $"by name: peer={ReferenceEquals(found, peer)}, offline={offline == null}");
                }
                catch (TargetInvocationException e) { return (false, $"RWT threw {e.InnerException?.GetType().Name}: {e.InnerException?.Message}"); }
                finally
                {
                    foreach (ServerClient c in new[] { sender, peer, scanner }) Network.ServerClients.TryRemove(c, out _);
                    h.UnpatchAll(h.Id);
                }
            });

            Check("Join: a renamed Workshop mod takes the name this server lists, matched by its Workshop id", () =>
            {
                var server = new List<(string, string)> { ("RimWorld Together", "3005289691"), ("Harmony", "2009463077"), ("KMH: Colony Nexus", "KMHPatch") };
                var client = new List<(string, string)> { ("Harmony", "2009463077"), ("RimWorld Together 1.7", "3005289691"), ("KMH: Colony Nexus", "KMHPatch") };
                var renames = JoinDiagnostics.Renames(server, client);
                bool ok = renames.Count == 1 && renames[0].index == 1 && renames[0].to == "RimWorld Together" && renames[0].from == "RimWorld Together 1.7";
                return (ok, string.Join(", ", renames.Select(x => $"{x.index}:{x.from}->{x.to}")));
            });

            Check("Join: no rename for a listed name, a folder id, an id two entries share, or a name the client already has", () =>
            {
                var server = new List<(string, string)> { ("Power Tab 2", "3528086894"), ("Local Mod", "LocalFolder"), ("Twin A", "1111111111"), ("Twin B", "1111111111"), ("Taken", "2222222222") };
                int listed = JoinDiagnostics.Renames(server, new List<(string, string)> { ("Power Tab 2", "3528086894") }).Count;
                int folder = JoinDiagnostics.Renames(server, new List<(string, string)> { ("Local Mod Renamed", "LocalFolder") }).Count;
                int shared = JoinDiagnostics.Renames(server, new List<(string, string)> { ("Twin C", "1111111111") }).Count;
                int taken = JoinDiagnostics.Renames(server, new List<(string, string)> { ("Taken v2", "2222222222"), ("Taken", "9999999999") }).Count;
                int renamed = JoinDiagnostics.Renames(server, new List<(string, string)> { ("Power Tab 2 - 1.6 Bug Fixed Version", "3528086894") }).Count;
                bool ok = listed == 0 && folder == 0 && shared == 0 && taken == 0 && renamed == 1;
                return (ok, $"listed {listed}, folder {folder}, shared id {shared}, name taken {taken}, renamed {renamed}");
            });

            Check("Join: a refused mod list names what is missing and what is not allowed, by name as RimWorld Together compares", () =>
            {
                var (missing, notAllowed) = JoinDiagnostics.Mismatch(
                    new List<(string, bool)> { ("Core", true), ("KMH: Colony Nexus", true), ("Royalty", false) },
                    new List<string> { "Core", "Royalty", "Fancy Mod" });
                bool ok = missing.SequenceEqual(new[] { "KMH: Colony Nexus" }) && notAllowed.SequenceEqual(new[] { "Fancy Mod" });
                return (ok, JoinDiagnostics.Describe(missing, notAllowed));
            });

            Check("Join: on a build that compares ModIDs, a hand copy of a required Workshop mod is named as missing and as not allowed", () =>
            {
                const string enforcer = "KMH - Forced Medieval (WTL Enforcer)";
                var server = new List<(string, string, bool)> { ("Core", "Core", true), (enforcer, "3639038218", true), ("Extra", "1234567890", false) };
                var client = new List<(string, string)> { ("Core", "Core"), (enforcer, "ForcedMedieval_WTL_Enforcer") };
                var (missing, notAllowed) = JoinDiagnostics.MismatchById(server, client);
                var (byName, _) = JoinDiagnostics.Mismatch(server.Select(s => (s.Item1, s.Item3)).ToList(), client.Select(c => c.Item1).ToList());
                bool ok = missing.Count == 1 && missing[0].Contains("3639038218") && notAllowed.Count == 1 && notAllowed[0].Contains("ForcedMedieval_WTL_Enforcer")
                       && byName.Count == 0
                       && Patch_PM_Mods_ModIdentity.ComparesIds(new List<string> { "get_ModID", "get_Type" })
                       && !Patch_PM_Mods_ModIdentity.ComparesIds(new List<string> { "get_ModID", "get_ModName" })
                       && !Patch_PM_Mods_ModIdentity.ComparesIds(new List<string> { "get_FileName" });
                return (ok, JoinDiagnostics.Describe(missing, notAllowed));
            });

            // An IPv6 address cut at its last group still names one household's /64, and a mapped IPv4 loses everything.
            Check("Join: an address in the log keeps the network, not the player - IPv4 to /24, IPv6 to /48", () =>
            {
                string v4 = JoinDiagnostics.MaskIp("203.0.113.45"), v6 = JoinDiagnostics.MaskIp("2001:db8:abcd:12:34:56:78:9a");
                string mapped = JoinDiagnostics.MaskIp("::ffff:203.0.113.45"), withPort = JoinDiagnostics.MaskIp("203.0.113.45:5555");
                string v6Port = JoinDiagnostics.MaskIp("[2001:db8:abcd:12::7]:5555");
                bool ok = v4 == "203.0.113.x" && v6 == "2001:db8:abcd::/48" && mapped == "203.0.113.x" && withPort == "203.0.113.x"
                       && v6Port == "2001:db8:abcd::/48" && JoinDiagnostics.MaskIp(null) == "?" && JoinDiagnostics.MaskIp("not-an-address") == "?";
                return (ok, $"{v4} {v6} mapped={mapped} port={withPort} v6port={v6Port}");
            });

            Check("Join: a stored join line is bounded - one line, 64-char name, 300-char detail, 64 chars per mod name", () =>
            {
                string hugeMod = new string('M', 500) + "\n[join] J1 forged line";
                string described = JoinDiagnostics.Describe(new List<string> { hugeMod, "Core" }, new List<string>());
                JoinDiagnostics.Record("203.0.113.9", "bad\r\n[join] forged " + new string('u', 200), "refused: " + new string('w', 400), described + new string('d', 2000));
                JoinDiagnostics.Event e = JoinDiagnostics.Snapshot(1)[0];
                bool oneLine = !(e.User + e.What + e.Detail + described).Contains('\n') && !(e.User + e.Detail).Contains('\r');
                bool ok = oneLine && e.User.Length <= JoinDiagnostics.MaxUser && e.What.Length <= JoinDiagnostics.MaxWhat
                       && e.Detail.Length <= JoinDiagnostics.MaxDetail && described.Length < 120 && described.Contains("Core");
                return (ok, $"user={e.User.Length} what={e.What.Length} detail={e.Detail.Length} described={described.Length} oneLine={oneLine}");
            });

#if RWT_RT
            Check("Connections: RimWorld Together's settlement removal and its old-session check exist in this generation", () =>
                (Patch_PM_Settlements_StaleRemoval.Target() != null && HarmonyLib.AccessTools.Method(typeof(PM_Login), "RemoveOldClientSessions") != null,
                 $"{Patch_PM_Settlements_StaleRemoval.Target()?.Name ?? "MISSING - the guard would be skipped"}"));

            // Unpatched, RWT calls the removal illegal and drops the player; a connection with no listener throws there instead.
            Check("Connections: removing a settlement this server no longer has, or another player's, keeps the player and removes nothing; removing your own still goes to RimWorld Together", () =>
            {
                var h = new HarmonyLib.Harmony("kmh.selftest.stale-settlement");
                var client = new ServerClient(null, null, createListener: false);
                client.GetData<UserFile>(new UserFile { Username = "selftest_settle" });
                const int gone = 987654321, held = 987654322, own = 987654323;
                string file = Path.Combine(Master.SettlementsPath, held + ".json"), ownFile = Path.Combine(Master.SettlementsPath, own + ".json");
                object Packet(int tile)
                {
                    var p = new PKT_PlayerSettlement();
                    PropertyInfo prop = typeof(PKT_PlayerSettlement).GetProperty("File");
                    object f = prop.GetValue(p) ?? Activator.CreateInstance(prop.PropertyType);
                    f.GetType().GetProperty("Tile").SetValue(f, tile);
                    prop.SetValue(p, f);
                    return p;
                }
                try
                {
                    bool atBoot = HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(Patch_PM_Settlements_StaleRemoval));
                    h.CreateClassProcessor(typeof(Patch_PM_Settlements_StaleRemoval)).Patch();
                    Directory.CreateDirectory(Master.SettlementsPath);
                    File.WriteAllText(file, "{\"Tile\":" + held + ",\"IconID\":0,\"IconColor\":0,\"Username\":\"selftest_settle_other\"}");
                    File.WriteAllText(ownFile, "{\"Tile\":" + own + ",\"IconID\":0,\"IconColor\":0,\"Username\":\"selftest_settle\"}");
                    Patch_PM_Settlements_StaleRemoval.Target().Invoke(null, new object[] { client, Packet(gone) });
                    Patch_PM_Settlements_StaleRemoval.Target().Invoke(null, new object[] { client, Packet(held) });
                    List<JoinDiagnostics.Event> seen = JoinDiagnostics.Snapshot(2);
                    bool kept = File.Exists(file);
                    bool toRwt = Patch_PM_Settlements_StaleRemoval.PrefixForTest(client, Packet(own));
                    bool ok = atBoot && seen.Count == 2 && seen[0].What == "kept connected: removed a settlement this server no longer has" && seen[0].Detail == "tile " + gone
                           && seen[1].What == "kept connected: did not remove another player's settlement" && seen[1].Detail == "tile " + held && kept && toRwt;
                    return (ok, $"applied at boot={atBoot}; {string.Join(" | ", seen.Select(e => e.What + " (" + e.Detail + ")"))}; other's file kept={kept}; own tile goes to RWT={toRwt}");
                }
                catch (TargetInvocationException e) { return (false, $"RWT threw {e.InnerException?.GetType().Name}: {e.InnerException?.Message}"); }
                finally { try { File.Delete(file); File.Delete(ownFile); } catch { } h.UnpatchAll(h.Id); }
            });

            Check("Connections: RimWorld Together's settlement add exists in this generation", () =>
                (Patch_PM_Settlements_OwnReAdd.Target() != null, Patch_PM_Settlements_OwnReAdd.Target()?.Name ?? "MISSING - the guard would be skipped"));

            // Unpatched, RWT calls the add illegal and drops the player; a connection with no listener throws there instead.
            Check("Connections: adding a settlement on a tile the server has, the player's own or another's, or on another player's quest site, keeps the player and changes nothing; a free tile and the player's own quest site still go to RimWorld Together", () =>
            {
                var h = new HarmonyLib.Harmony("kmh.selftest.own-settlement");
                var client = new ServerClient(null, null, createListener: false);
                client.GetData<UserFile>(new UserFile { Username = "selftest_settle" });
                const int own = 987654331, other = 987654332, free = 987654333;
                // Quest sites only on real world tiles: the store refuses anything past MaxTileId, which left nothing reserved.
                const int quest = Features.World.QuestSiteStore.MaxTileId - 4331, ownQuest = Features.World.QuestSiteStore.MaxTileId - 4332;
                const string questOwner = "selftest_settle_quest";
                string ownFile = Path.Combine(Master.SettlementsPath, own + ".json"), otherFile = Path.Combine(Master.SettlementsPath, other + ".json");
                object Packet(int tile)
                {
                    var p = new PKT_PlayerSettlement();
                    PropertyInfo prop = typeof(PKT_PlayerSettlement).GetProperty("File");
                    object f = prop.GetValue(p) ?? Activator.CreateInstance(prop.PropertyType);
                    f.GetType().GetProperty("Tile").SetValue(f, tile);
                    prop.SetValue(p, f);
                    return p;
                }
                try
                {
                    bool atBoot = HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(Patch_PM_Settlements_OwnReAdd));
                    h.CreateClassProcessor(typeof(Patch_PM_Settlements_OwnReAdd)).Patch();
                    Directory.CreateDirectory(Master.SettlementsPath);
                    File.WriteAllText(ownFile, "{\"Tile\":" + own + ",\"IconID\":0,\"IconColor\":0,\"Username\":\"selftest_settle\"}");
                    File.WriteAllText(otherFile, "{\"Tile\":" + other + ",\"IconID\":0,\"IconColor\":0,\"Username\":\"selftest_settle_other\"}");
                    Patch_PM_Settlements_OwnReAdd.Target().Invoke(null, new object[] { client, Packet(own) });
                    Patch_PM_Settlements_OwnReAdd.Target().Invoke(null, new object[] { client, Packet(other) });
                    bool reserved = Features.World.QuestSiteStore.Replace(questOwner, new[] { quest }, null, null, DateTime.UtcNow).Kept == 1
                                  & Features.World.QuestSiteStore.Replace("selftest_settle", new[] { ownQuest }, null, null, DateTime.UtcNow).Kept == 1;
                    bool questToRwt = Patch_PM_Settlements_OwnReAdd.PrefixForTest(client, Packet(quest));
                    List<JoinDiagnostics.Event> seen = JoinDiagnostics.Snapshot(3);
                    bool otherKept = File.ReadAllText(otherFile).Contains("\"selftest_settle_other\"");
                    bool freeToRwt = Patch_PM_Settlements_OwnReAdd.PrefixForTest(client, Packet(free));
                    bool ownQuestToRwt = Patch_PM_Settlements_OwnReAdd.PrefixForTest(client, Packet(ownQuest));
                    bool ok = atBoot && seen.Count == 3 && seen[0].What == "kept connected: re-added its own settlement" && seen[0].Detail == "tile " + own
                           && seen[1].What == "kept connected: did not add a settlement on another player's tile" && seen[1].Detail == "tile " + other && otherKept && freeToRwt
                           && !questToRwt && seen[2].What == "kept connected: did not add a settlement on another player's quest site" && seen[2].Detail == "tile " + quest && ownQuestToRwt && reserved;
                    return (ok, $"applied at boot={atBoot}; {string.Join(" | ", seen.Select(e => e.What + " (" + e.Detail + ")"))}; other's owner kept={otherKept}; a free tile goes to RWT={freeToRwt}; another's quest site refused={!questToRwt}; own quest site goes to RWT={ownQuestToRwt}; both quest sites reserved={reserved}");
                }
                catch (TargetInvocationException e) { return (false, $"RWT threw {e.InnerException?.GetType().Name}: {e.InnerException?.Message}"); }
                finally
                {
                    try { File.Delete(ownFile); File.Delete(otherFile); } catch { }
                    Features.World.QuestSiteStore.ClearForTest(questOwner); Features.World.QuestSiteStore.ClearForTest("selftest_settle");
                    h.UnpatchAll(h.Id);
                }
            });

            Check("Connections: RimWorld Together's map upload exists in this generation", () =>
                (Patch_PM_Map_OthersTile.Target() != null, Patch_PM_Map_OthersTile.Target()?.Name ?? "MISSING - the guard would be skipped"));

            // Unpatched, 26.11.2.1 calls the upload illegal and drops the player; older builds store it over the owner's map.
            Check("Connections: uploading a map for another player's tile keeps the player and stores nothing; the player's own tile and a free tile still go to RimWorld Together", () =>
            {
                var h = new HarmonyLib.Harmony("kmh.selftest.others-map");
                var client = new ServerClient(null, null, createListener: false);
                client.GetData<UserFile>(new UserFile { Username = "selftest_settle" });
                const int own = 987654341, other = 987654342, free = 987654343;
                string ownFile = Path.Combine(Master.SettlementsPath, own + ".json"), otherFile = Path.Combine(Master.SettlementsPath, other + ".json");
                string otherMap = Path.Combine(Master.MapsPath, other + ".json");
                object Packet(int tile)
                {
                    var p = new PKT_Map();
                    HarmonyLib.Traverse.Create(p).Property("Tile").SetValue(tile);
                    HarmonyLib.Traverse.Create(p).Property("Bytes").SetValue(new byte[] { 1 });
                    return p;
                }
                try
                {
                    bool atBoot = HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(Patch_PM_Map_OthersTile));
                    h.CreateClassProcessor(typeof(Patch_PM_Map_OthersTile)).Patch();
                    Directory.CreateDirectory(Master.SettlementsPath); Directory.CreateDirectory(Master.MapsPath);
                    File.WriteAllText(ownFile, "{\"Tile\":" + own + ",\"IconID\":0,\"IconColor\":0,\"Username\":\"selftest_settle\"}");
                    File.WriteAllText(otherFile, "{\"Tile\":" + other + ",\"IconID\":0,\"IconColor\":0,\"Username\":\"selftest_settle_other\"}");
                    Patch_PM_Map_OthersTile.Target().Invoke(null, new object[] { client, Packet(other) });
                    JoinDiagnostics.Event e = JoinDiagnostics.Snapshot(1)[0];
                    bool stored = File.Exists(otherMap);
                    bool ownToRwt = Patch_PM_Map_OthersTile.PrefixForTest(client, Packet(own)), freeToRwt = Patch_PM_Map_OthersTile.PrefixForTest(client, Packet(free));
                    bool ok = atBoot && e.What == "kept connected: did not store a map for another player's tile" && e.Detail == "tile " + other && !stored && ownToRwt && freeToRwt;
                    return (ok, $"applied at boot={atBoot}; {e.What} ({e.Detail}); map stored={stored}; own tile goes to RWT={ownToRwt}, a free tile={freeToRwt}");
                }
                catch (TargetInvocationException e) { return (false, $"RWT threw {e.InnerException?.GetType().Name}: {e.InnerException?.Message}"); }
                finally { try { File.Delete(ownFile); File.Delete(otherFile); File.Delete(otherMap); } catch { } h.UnpatchAll(h.Id); }
            });
            Check("Join: the mod check and the refusal RimWorld Together sends exist in this generation", () =>
                (Patch_PM_Mods_ModIdentity.Target() != null && Patch_PM_Login_DenyDiagnostics.Target() != null,
                 $"{Patch_PM_Mods_ModIdentity.Target()?.Name ?? "MISSING"}, {Patch_PM_Login_DenyDiagnostics.Target()?.Name ?? "MISSING"}"));
            Check("Join: the refusal detail compares mods the way this build's own check does, read from its code", () =>
            {
                List<string> calls = KmhIlReader.CallsMadeBy(Patch_PM_Mods_ModIdentity.Target());
                bool seen = calls.Contains("get_ModID") || calls.Contains("get_ModName") || calls.Contains("get_FileName");
                string rwt = Features.Global.GlobalStatusProbe.RwtVersion();
                bool known = Version.TryParse(rwt, out Version v);
                bool byId = Patch_PM_Mods_ModIdentity.MatchesById;
                return (seen && known && byId == (v >= new Version(26, 11, 2, 1)) && byId == Patch_PM_Mods_ModIdentity.ComparesIds(calls),
                        $"RWT {rwt} {(byId ? "by ModID" : "by name")}; reads {string.Join(",", calls.Where(c => c.StartsWith("get_Mod") || c == "get_FileName").Distinct())}");
            });

            // Built from this build's own types, as a join delivers them: the prefix reaches them only by member name.
            Check("Join: a renamed Workshop mod takes its listed name only where this build compares names, and a hand copy is named where it compares ModIDs", () =>
            {
                System.Reflection.PropertyInfo cfgProp = typeof(Master).GetProperty("ModConfig");
                Type cfgType = cfgProp?.PropertyType;
                System.Reflection.PropertyInfo listProp = cfgType?.GetProperty("ModConfigs");
                Type dataType = listProp?.PropertyType.GetGenericArguments().FirstOrDefault();
                System.Reflection.PropertyInfo nameProp = dataType?.GetProperty("ModName") ?? dataType?.GetProperty("FileName");
                if (nameProp == null || dataType.GetProperty("ModID") == null) return (false, "no ModConfig.ModConfigs[].ModName/ModID on this build");
                object Entry(string name, string id, string type)
                {
                    object d = Activator.CreateInstance(dataType);
                    nameProp.SetValue(d, name);
                    dataType.GetProperty("ModID").SetValue(d, id);
                    System.Reflection.PropertyInfo tp = dataType.GetProperty("Type");
                    if (tp != null && type != null) tp.SetValue(d, Enum.Parse(tp.PropertyType, type));
                    return d;
                }
                object Config(params object[] entries)
                {
                    object c = Activator.CreateInstance(cfgType);
                    var list = (System.Collections.IList)Activator.CreateInstance(listProp.PropertyType);
                    foreach (object e in entries) list.Add(e);
                    listProp.SetValue(c, list);
                    return c;
                }
                object had = cfgProp.GetValue(null);
                try
                {
                    cfgProp.SetValue(null, Config(Entry("Power Tab", "3528086894", "Required"), Entry("Local Thing", "LocalFolder", "Required")));
                    object client = Config(Entry("Power Tab (1.7)", "3528086894", null), Entry("Local Thing 1.7", "LocalFolder", null));
                    Patch_PM_Mods_ModIdentity.PrefixForTest(null, client);
                    var sent = (System.Collections.IList)listProp.GetValue(client);
                    string workshop = (string)nameProp.GetValue(sent[0]), local = (string)nameProp.GetValue(sent[1]);
                    string expected = Patch_PM_Mods_ModIdentity.MatchesById ? "Power Tab (1.7)" : "Power Tab";
                    bool ok = workshop == expected && local == "Local Thing 1.7";

                    const string enforcer = "KMH - Forced Medieval (WTL Enforcer)";
                    cfgProp.SetValue(null, Config(Entry(enforcer, "3639038218", "Required")));
                    string detail = Patch_PM_Mods_ModIdentity.DetailForTest(Config(Entry(enforcer, "ForcedMedieval_WTL_Enforcer", null)));
                    bool handCopy = Patch_PM_Mods_ModIdentity.MatchesById
                        ? detail.Contains("3639038218") && detail.Contains("ForcedMedieval_WTL_Enforcer")
                        : detail.Length == 0;
                    return (ok && handCopy, $"workshop mod reported as '{workshop}', local mod as '{local}'; hand copy: '{detail}'");
                }
                finally { cfgProp.SetValue(null, had); }
            });

            Check("Connections: RimWorld Together's map object handler and packet reader exist in this generation", () =>
                (Patch_PM_WorldObject_KeepConnection.Target() != null && Patch_Listener_DropDiagnostics.Target() != null,
                 $"{Patch_PM_WorldObject_KeepConnection.Target()?.Name ?? "MISSING"}, {Patch_Listener_DropDiagnostics.Target()?.Name ?? "MISSING"}"));

            // Unpatched, a WorldObject packet error drops the player with nothing in either log saying why.
            Check("Connections: a map object RimWorld Together cannot record keeps the player; any other packet error is logged and still ends the connection; a lost socket is not logged", () =>
            {
                var boom = new InvalidOperationException("tile taken");
                Exception kept = Patch_PM_WorldObject_KeepConnection.FinalizerForTest(boom, null);
                Exception clean = Patch_PM_WorldObject_KeepConnection.FinalizerForTest(null, null);
                var locked = new IOException("The process cannot access the file because it is being used by another process.");
                Exception dropped = Patch_Listener_DropDiagnostics.FinalizerForTest(locked, null);
                var gone = new IOException("Unable to read data from the transport connection.", new System.Net.Sockets.SocketException(10054));
                Exception lost = Patch_Listener_DropDiagnostics.FinalizerForTest(gone, null);
                List<JoinDiagnostics.Event> seen = JoinDiagnostics.Snapshot(2);
                IOException deep = null;
                try { using (File.Open(Path.Combine(Path.GetTempPath(), "kmh-selftest-" + Guid.NewGuid().ToString("N"), "absent"), FileMode.Open)) { } }
                catch (IOException ex) { deep = ex; }
                string named = JoinDiagnostics.ErrorText(deep);
                string throughRwt;
                try { RTShared.Misc.Serializer.SerializeFromFile<object>(Path.Combine(Path.GetTempPath(), "kmh-selftest-" + Guid.NewGuid().ToString("N") + ".json")); throughRwt = "no error"; }
                catch (Exception ex) { throughRwt = JoinDiagnostics.ErrorText(ex); }
                bool via = named.Contains(" via ", StringComparison.Ordinal) && named.Contains(nameof(KmhRwtLoginGuardSelfTest), StringComparison.Ordinal)
                           && throughRwt.Contains("via " + nameof(KmhRwtLoginGuardSelfTest), StringComparison.Ordinal);
                bool ok = kept == null && clean == null && ReferenceEquals(dropped, locked) && ReferenceEquals(lost, gone) && via
                       && seen.Count == 2 && seen[0].What.StartsWith("kept connected", StringComparison.Ordinal) && seen[0].Detail.Contains("tile taken")
                       && seen[1].What.StartsWith("dropped", StringComparison.Ordinal) && seen[1].Detail.Contains("being used by another process");
                return (ok, $"map object suppressed={kept == null}, packet error rethrown={ReferenceEquals(dropped, locked)}, socket loss rethrown={ReferenceEquals(lost, gone)}; a framework error names the caller {via} ({named} | {throughRwt}); "
                          + string.Join(" | ", seen.Select(e => e.What + ": " + e.Detail)));
            });
#else
            Check("Connections: the settlement removal guard is skipped on generations it was not written for", () =>
                (Patch_PM_Settlements_StaleRemoval.Target() == null, ""));
            Check("Connections: the own-settlement guard is skipped on generations it was not written for", () =>
                (Patch_PM_Settlements_OwnReAdd.Target() == null, ""));
            Check("Connections: the map upload guard is skipped on generations it was not written for", () =>
                (Patch_PM_Map_OthersTile.Target() == null, ""));
#endif

            Check("Simulated players: RWT is told a simulated player is offline, and asking about a person runs RWT's own check", () =>
            {
                using (SimulatedAccounts.UseForTest(new SimulatedAccountsFile { Accounts = new List<string> { "SimA" } }))
                {
                    bool sim = true, person = true, nobody = true;
                    bool simRunsRwt = SimulatedColonyGate.OfflineIfSimulated("sima", ref sim);
                    bool personRunsRwt = SimulatedColonyGate.OfflineIfSimulated("bob", ref person);
                    bool nobodyRunsRwt = SimulatedColonyGate.OfflineIfSimulated(null, ref nobody);
                    bool ok = !simRunsRwt && !sim && personRunsRwt && person && nobodyRunsRwt;
                    return (ok, $"sim: runs RWT {simRunsRwt}, online {sim}; person: runs RWT {personRunsRwt}; no name: runs RWT {nobodyRunsRwt}");
                }
            });

            Check("Simulated players: a damaged accounts file keeps the last list, so sims never start counting as people", () =>
            {
                string path = SimulatedAccounts.FilePath;
                string had = System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : null;
                try
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                    System.IO.File.WriteAllText(path, "{\"Accounts\":[\"SimFile\"]}");
                    SimulatedAccounts.Reload();
                    bool before = SimulatedAccounts.IsSimulated("SimFile");
                    System.IO.File.WriteAllText(path, "{\"Accounts\":[\"SimFile\"");
                    System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
                    SimulatedAccounts.Reload();
                    bool after = SimulatedAccounts.IsSimulated("SimFile");
                    bool fileKept = System.IO.File.Exists(path);
                    return (before && after && fileKept, $"before={before} afterDamage={after} fileLeftInPlace={fileKept}");
                }
                finally
                {
                    if (had != null) System.IO.File.WriteAllText(path, had);
                    else if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
                    SimulatedAccounts.Reload();
                }
            });

            Check("Simulated players: a login that arrives while the list reloads waits for it, so a sim is never held as a person", () =>
            {
                string path = SimulatedAccounts.FilePath;
                string had = System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : null;
                bool second = false, answeredMidLoad = false;
                try
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                    System.IO.File.WriteAllText(path, "{\"Accounts\":[\"SimRace1\",\"SimRace2\"]}");
                    SimulatedAccounts.Reload();
                    var other = new System.Threading.Thread(() => { try { second = SimulatedAccounts.IsSimulated("SimRace2"); } catch { } });
                    SimulatedAccounts.BeforeLoadForTest = () => { other.Start(); answeredMidLoad = other.Join(500); };
                    bool first = SimulatedAccounts.IsSimulated("SimRace1");
                    bool done = other.Join(10000);
                    return (first && done && second, $"first={first} second={second} secondFinished={done} answeredMidLoad={answeredMidLoad}");
                }
                finally
                {
                    SimulatedAccounts.BeforeLoadForTest = null;
                    if (had != null) System.IO.File.WriteAllText(path, had);
                    else if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
                    SimulatedAccounts.Reload();
                }
            });

            Check("Simulated players: an online visit or raid on a simulated colony is answered unavailable, any other goes to RWT", () =>
            {
                Func<int, string> owner = SimulatedColonyGate.OwnerAt;
                Action<object> send = SimulatedColonyGate.SendUnavailable;
                var sent = new List<object>();
                try
                {
                    using (SimulatedAccounts.UseForTest(new SimulatedAccountsFile { Accounts = new List<string> { "SimA" } }))
                    {
                        SimulatedColonyGate.OwnerAt = t => t == 7 ? "SimA" : t == 8 ? "bob" : null;
                        SimulatedColonyGate.SendUnavailable = c => sent.Add(c);
                        object asker = new object();
                        bool simRunsRwt = SimulatedColonyGate.UnavailableIfSimulated(asker, new SyncPacket { ToTile = 7 });
                        bool personRunsRwt = SimulatedColonyGate.UnavailableIfSimulated(asker, new SyncPacket { ToTile = 8 });
                        bool emptyRunsRwt = SimulatedColonyGate.UnavailableIfSimulated(asker, new SyncPacket { ToTile = 9 });
                        bool ok = !simRunsRwt && personRunsRwt && emptyRunsRwt && sent.Count == 1 && ReferenceEquals(sent[0], asker);
                        return (ok, $"sim: runs RWT {simRunsRwt}; person: {personRunsRwt}; empty tile: {emptyRunsRwt}; unavailable sent {sent.Count}");
                    }
                }
                finally { SimulatedColonyGate.OwnerAt = owner; SimulatedColonyGate.SendUnavailable = send; }
            });

            Check("Simulated players: the directory's player count includes simulated sessions, not one still logging in", () =>
            {
                using (SimulatedAccounts.UseForTest(new SimulatedAccountsFile { Accounts = new List<string> { "SimA" } }))
                {
                    int n = Features.Global.GlobalStatusProbe.Players(new[] { "SimA", "bob", "?" });
                    return (n == 2, $"SimA, bob and a session still logging in count as {n}");
                }
            });

            Check("Simulated players: colonies are removed only with nobody online; a session still logging in and a simulated one are nobody", () =>
            {
                using (SimulatedAccounts.UseForTest(new SimulatedAccountsFile { Accounts = new List<string> { "SimA" } }))
                {
                    string nobody = SimulatedColonies.RemovalRefusal(new[] { "SimA", "?" }, new[] { "sima" });
                    string rwtPerson = SimulatedColonies.RemovalRefusal(new[] { "SimA", "bob" }, new string[0]);
                    string linkedPerson = SimulatedColonies.RemovalRefusal(new[] { "SimA" }, new[] { "ann" });
                    bool ok = nobody == null && rwtPerson != null && linkedPerson != null;
                    return (ok, $"nobody: {nobody ?? "allowed"} | RWT person: {rwtPerson ?? "allowed"} | linked person: {linkedPerson ?? "allowed"}");
                }
            });

            Check("Simulated players: only a registered account's settlements are listed, with their uploaded maps", () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "kmh-simcol-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                try
                {
                    string settlements = Path.Combine(root, "Settlements"), maps = Path.Combine(root, "Maps");
                    Directory.CreateDirectory(settlements); Directory.CreateDirectory(maps);
                    File.WriteAllText(Path.Combine(settlements, "5.json"), "{\"Tile\":5,\"IconID\":0,\"IconColor\":0,\"Username\":\"SimA\"}");
                    File.WriteAllText(Path.Combine(settlements, "6.json"), "{\"Tile\":6,\"IconID\":0,\"IconColor\":0,\"Username\":\"bob\"}");
                    File.WriteAllText(Path.Combine(settlements, "9.json"), "{\"Tile\":9,\"IconID\":0,\"IconColor\":0,\"Username\":\"sima\"}");
                    File.WriteAllText(Path.Combine(maps, "5.json"), "x");
                    File.WriteAllText(Path.Combine(maps, "6.json"), "x");
                    using (SimulatedAccounts.UseForTest(new SimulatedAccountsFile { Accounts = new List<string> { "SimA" } }))
                    {
                        List<SimulatedColonies.Colony> found = SimulatedColonies.Find(settlements, maps, SimulatedAccounts.IsSimulated);
                        string got = string.Join(" ", found.Select(c => $"{c.Tile}:{c.Username}:{(c.HasMap ? "map" : "nomap")}"));
                        return (got == "5:SimA:map 9:sima:nomap", got);
                    }
                }
                finally { try { Directory.Delete(root, true); } catch { } }
            });

#if RWT_RT
            Check("Simulated players: the RWT methods the gate and the removal use exist in this generation", () =>
            {
                bool removal = SimulatedColonyGate.RwtType("PacketManagers.PM_Settlements")?.GetMethod("RemoveSettlement")?.GetParameters().Length == 2;
                bool ok = SimulatedColonyGate.ConnectedTarget() != null && SimulatedColonyGate.SessionTarget() != null && removal;
                return (ok, $"connected check {SimulatedColonyGate.ConnectedTarget()?.Name ?? "MISSING"}, session {SimulatedColonyGate.SessionTarget()?.Name ?? "MISSING"}, removal {removal}");
            });

            string HashFiles(Action<string, string, string, string> body)
            {
                string root = Path.Combine(Path.GetTempPath(), "kmh-rwthash-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                string users = Path.Combine(root, "Users"), saves = Path.Combine(root, "Saves"), guilds = Path.Combine(root, "Guilds");
                try
                {
                    foreach (string d in new[] { users, saves, guilds }) Directory.CreateDirectory(d);
                    File.WriteAllText(Path.Combine(users, "HA.json"), "{\"Username\":\"alice\",\"Hash\":\"HA\"}");
                    File.WriteAllText(Path.Combine(users, "bob.json"), "{\"Username\":\"bob\",\"Hash\":\"HB\"}");
                    File.WriteAllText(Path.Combine(users, "HC.json"), "{\"Username\":\"carol\",\"Hash\":\"HC\"}");
                    File.WriteAllText(Path.Combine(saves, "alice.json"), "A");
                    File.WriteAllText(Path.Combine(saves, "bob.json"), "B");
                    File.WriteAllText(Path.Combine(guilds, "Smiths.json"), "{\"Name\":\"Smiths\",\"IconID\":4,\"IconColor\":2,\"GuildMembers\":[{\"Username\":\"alice\",\"Rank\":2}]}");
                    body(users, saves, guilds, Path.Combine(root, "park"));
                    return string.Join(" ", Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                        .Select(f => f.Substring(root.Length + 1).Replace('\\', '/') + "=" + File.ReadAllText(f).Length).OrderBy(s => s, StringComparer.Ordinal));
                }
                finally { try { Directory.Delete(root, true); } catch { } }
            }
            Func<string, string> fakeHash = s => "G" + s.ToUpperInvariant();

            Check("RWT files: on an RWT that finds saves by hash, each returning player's save is renamed to the account's hash name and an old RWT guild gets its hash, keeping its members", () =>
            {
                RwtHashKeyMigration.Outcome o = null;
                string guild = null;
                string files = HashFiles((u, s, g, park) =>
                {
                    o = RwtHashKeyMigration.Run(u, s, g, park, fakeHash);
                    string p = Path.Combine(g, "GSMITHS.json");
                    guild = File.Exists(p) ? File.ReadAllText(p) : "";
                    bool moved = File.ReadAllText(Path.Combine(s, "HA.json")) == "A" && File.ReadAllText(Path.Combine(s, "HB.json")) == "B";
                    if (!moved) o.Failures.Add("save contents");
                });
                bool ok = o.Saves == 2 && o.Guilds == 1 && o.Parked == 0 && o.Failures.Count == 0
                       && guild.Contains("\"Hash\": \"GSMITHS\"") && guild.Contains("alice") && guild.Contains("\"IconID\": 4")
                       && !files.Contains("Saves/alice.json") && !files.Contains("Saves/bob.json") && !files.Contains("Guilds/Smiths.json");
                return (ok, $"saves {o.Saves}, guilds {o.Guilds}, parked {o.Parked}, failures {string.Join("; ", o.Failures)} | {files}");
            });

            Check("RWT files: a second run changes nothing, and a save left under both names keeps the account one and moves the older one aside rather than letting RWT delete it", () =>
            {
                RwtHashKeyMigration.Outcome again = null, both = null;
                string kept = null, parked = null;
                HashFiles((u, s, g, park) =>
                {
                    RwtHashKeyMigration.Run(u, s, g, park, fakeHash);
                    again = RwtHashKeyMigration.Run(u, s, g, park, fakeHash);
                    File.WriteAllText(Path.Combine(s, "alice.json"), "older");
                    both = RwtHashKeyMigration.Run(u, s, g, park, fakeHash);
                    kept = File.ReadAllText(Path.Combine(s, "HA.json"));
                    string p = Path.Combine(park, "Saves", "alice.json");
                    parked = File.Exists(p) ? File.ReadAllText(p) : "missing";
                    if (File.Exists(Path.Combine(s, "alice.json"))) parked += " (still in Saves)";
                });
                bool ok = again.Saves + again.Guilds + again.Parked == 0 && both.Parked == 1 && both.Saves == 0 && kept == "A" && parked == "older";
                return (ok, $"second run {again.Saves}/{again.Guilds}/{again.Parked}; both names: parked {both.Parked}, kept '{kept}', parked copy '{parked}'");
            });

            Check("RWT files: a save goes only to the account whose name matches its file exactly; two accounts with one name, or an account with no hash, stop the boot and leave the save alone", () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "kmh-rwthash-own-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                string users = Path.Combine(root, "Users"), saves = Path.Combine(root, "Saves");
                try
                {
                    Directory.CreateDirectory(users); Directory.CreateDirectory(saves);
                    File.WriteAllText(Path.Combine(users, "a-dana.json"), "{\"Username\":\"dana\",\"Hash\":\"HL\"}");
                    File.WriteAllText(Path.Combine(users, "b-Dana.json"), "{\"Username\":\"Dana\",\"Hash\":\"HD\"}");
                    File.WriteAllText(Path.Combine(users, "c1.json"), "{\"Username\":\"Eve\",\"Hash\":\"HE1\"}");
                    File.WriteAllText(Path.Combine(users, "c2.json"), "{\"Username\":\"Eve\",\"Hash\":\"HE2\"}");
                    File.WriteAllText(Path.Combine(users, "d.json"), "{\"Username\":\"Finn\",\"Hash\":\"\"}");
                    File.WriteAllText(Path.Combine(saves, "Dana.json"), "D");
                    File.WriteAllText(Path.Combine(saves, "Eve.json"), "E");
                    File.WriteAllText(Path.Combine(saves, "Finn.json"), "F");
                    RwtHashKeyMigration.Outcome o = RwtHashKeyMigration.Run(users, saves, Path.Combine(root, "Guilds"), Path.Combine(root, "park"), fakeHash);
                    var left = new HashSet<string>(Directory.GetFiles(saves).Select(Path.GetFileName), StringComparer.Ordinal);
                    bool dana = left.Contains("HD.json") && File.ReadAllText(Path.Combine(saves, "HD.json")) == "D" && !left.Contains("HL.json");
                    bool kept = left.Contains("Eve.json") && left.Contains("Finn.json") && left.Count == 3;
                    bool stopped = o.Failures.Count == 2 && o.Failures.Exists(f => f.Contains("Eve")) && o.Failures.Exists(f => f.Contains("Finn"));
                    return (dana && kept && stopped && o.Saves == 1, $"Dana's save to Dana {dana}, others left alone {kept} ({string.Join(" ", left)}), stopped {stopped}: {string.Join("; ", o.Failures)}");
                }
                finally { try { Directory.Delete(root, true); } catch { } }
            });

            Check("RWT files: a save that cannot be renamed stops the boot and stays where it was", () =>
            {
                RwtHashKeyMigration.Outcome o = null;
                bool stayed = false;
                HashFiles((u, s, g, park) =>
                {
                    Directory.CreateDirectory(Path.Combine(s, "HA.json", "blocker"));
                    o = RwtHashKeyMigration.Run(u, s, g, park, fakeHash);
                    stayed = File.Exists(Path.Combine(s, "alice.json"));
                });
                bool ok = o.Failures.Count == 1 && o.Failures[0].Contains("alice") && stayed && o.Saves == 1;
                return (ok, $"failures {o.Failures.Count}, alice's save still in place {stayed}, others renamed {o.Saves}");
            });

            Check("RWT files: on an RWT that finds a player's guild by hash, each player and site in an RWT guild gets the guild's hash once, keeping its old name, its other values and an untouched copy", () =>
            {
                RwtHashKeyMigration.Outcome o = null, again = null;
                string alice = "", bob = "", carol = "", site = "", plain = "", kept = "";
                const string since = "\"Since\":\"2026-11-21T10:00:00.0000000+00:00\"";
                HashFiles((u, s, g, park) =>
                {
                    string sites = Path.Combine(Path.GetDirectoryName(u), "Sites");
                    Directory.CreateDirectory(sites);
                    File.WriteAllText(Path.Combine(u, "HA.json"), "{\"Username\":\"alice\",\"Hash\":\"HA\",\"GuildName\":\"Smiths\"," + since + "}");
                    File.WriteAllText(Path.Combine(u, "bob.json"), "{\"Username\":\"bob\",\"Hash\":\"HB\",\"GuildName\":\"Smiths\",\"GuildHash\":\"OWN\"}");
                    File.WriteAllText(Path.Combine(sites, "12.json"), "{\"Tile\":12,\"Username\":\"alice\",\"GuildName\":\"Smiths\"}");
                    File.WriteAllText(Path.Combine(sites, "13.json"), "{\"Tile\":13,\"Username\":\"carol\",\"GuildName\":\"\"}");
                    o = RwtHashKeyMigration.Run(u, s, g, park, fakeHash, sitesDir: sites, guildLinksByHash: true);
                    again = RwtHashKeyMigration.Run(u, s, g, park, fakeHash, sitesDir: sites, guildLinksByHash: true);
                    alice = File.ReadAllText(Path.Combine(u, "HA.json"));
                    bob = File.ReadAllText(Path.Combine(u, "bob.json"));
                    carol = File.ReadAllText(Path.Combine(u, "HC.json"));
                    site = File.ReadAllText(Path.Combine(sites, "12.json"));
                    plain = File.ReadAllText(Path.Combine(sites, "13.json"));
                    string p = Path.Combine(park, "Users", "HA.json");
                    kept = File.Exists(p) ? File.ReadAllText(p) : "missing";
                });
                bool aliceOk = alice.Contains("\"GuildHash\": \"GSMITHS\"") && alice.Contains("\"GuildName\": \"Smiths\"") && alice.Contains("2026-11-21T10:00:00.0000000+00:00");
                bool othersOk = bob.Contains("\"GuildHash\":\"OWN\"") && !carol.Contains("GuildHash") && site.Contains("\"GuildHash\": \"GSMITHS\"") && !plain.Contains("GuildHash");
                bool keptOk = kept.Contains("\"GuildName\":\"Smiths\"") && !kept.Contains("GuildHash");
                bool ok = o.GuildLinks == 2 && o.Failures.Count == 0 && again.Pending == 0 && again.Failures.Count == 0 && aliceOk && othersOk && keptOk;
                return (ok, $"links {o.GuildLinks}, second run {again.Pending}, failures {string.Join("; ", o.Failures.Concat(again.Failures))}; alice {aliceOk}, others {othersOk}, original kept {keptOk}");
            });

            // A power cut can only be read from the code: each rewrite goes through one flushed write, never a bare WriteAllText.
            Check("RWT files: a rewritten player, site or guild file is flushed to disk before it replaces the original", () =>
            {
                const string type = "KMHServerAddon.Maintenance.RwtHashKeyMigration";
                List<string> run = KmhIlReader.CallsMadeBy(type, "Run"), links = KmhIlReader.CallsMadeBy(type, "LinkGuildsByHash");
                List<string> write = KmhIlReader.CallsMadeBy(type, "WriteDurably");
                bool ok = run.Contains("WriteDurably") && links.Contains("WriteDurably") && !run.Contains("WriteAllText") && !links.Contains("WriteAllText")
                       && write.Contains("Flush") && write.IndexOf("Move") > write.IndexOf("Flush");
                return (ok, $"Run: {string.Join(",", run.Where(c => c.StartsWith("Write") || c == "Move"))}; LinkGuildsByHash: {string.Join(",", links.Where(c => c.StartsWith("Write") || c == "Move"))}; write: {string.Join(",", write)}");
            });

            Check("RWT guilds: with an RWT guild on the server, a player in no guild is looked up as in no guild instead of throwing at login", () =>
            {
                var h = new HarmonyLib.Harmony("kmh.selftest.no-guild");
                string g0 = Master.GuildsPath;
                string dir = Path.Combine(Path.GetTempPath(), "kmh-noguild-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                try
                {
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "G.json"), "{\"Name\":\"Smiths\",\"Hash\":\"G\",\"IconID\":1,\"IconColor\":1,\"GuildMembers\":[]}");
                    Master.GuildsPath = dir;
                    bool atBoot = HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(Patch_GuildManagerH_NoGuild));
                    MethodBase find = Patch_GuildManagerH_NoGuild.Target();
                    if (find == null)
                    {
                        MethodBase byHash = Patch_GuildManagerH_NoGuild.UpstreamLookup();
                        if (byHash == null) return (false, "RWT has neither GetGuildFromName nor GetGuildFromHash - unknown guild lookup");
                        object noneH = byHash.Invoke(null, new object[] { null });
                        object foundH = byHash.Invoke(null, new object[] { "G" });
                        bool okH = atBoot && noneH == null && foundH != null;
                        return (okH, $"RWT looks guilds up by hash and handles no guild itself (patch not needed here): no guild -> {noneH ?? "none"}, guild G -> {(foundH == null ? "none" : "found")}");
                    }
                    h.CreateClassProcessor(typeof(Patch_GuildManagerH_NoGuild)).Patch();
                    object none = find.Invoke(null, new object[] { null });
                    object other = find.Invoke(null, new object[] { "Nobody" });
                    bool ok = atBoot && none == null && other == null && Patch_GuildManagerH_NoGuild.PrefixForTest("Smiths") == "Smiths";
                    return (ok, $"patched at boot {atBoot}, no guild -> {none ?? "none"}, unknown guild -> {other ?? "none"}");
                }
                catch (TargetInvocationException ex) { return (false, $"RWT threw {ex.InnerException?.GetType().Name}: {ex.InnerException?.Message}"); }
                finally { h.UnpatchAll(h.Id); Master.GuildsPath = g0; try { Directory.Delete(dir, true); } catch { } }
            });

            Check("RWT files: an RWT release whose layout was not checked renames nothing; it refuses to start while old-named saves remain, and starts once none do", () =>
            {
                string u0 = Master.UsersPath, s0 = Master.SavesPath, g0 = Master.GuildsPath;
                bool startsWithOld = true, untouched = false, startsWhenDone = false;
                try
                {
                    HashFiles((u, s, g, park) =>
                    {
                        Master.UsersPath = u; Master.SavesPath = s; Master.GuildsPath = g;
                        startsWithOld = RwtHashKeyMigration.RunAtBoot("26.12.9.1");
                        untouched = File.Exists(Path.Combine(s, "alice.json")) && !File.Exists(Path.Combine(s, "HA.json")) && File.Exists(Path.Combine(g, "Smiths.json"));
                        RwtHashKeyMigration.Run(u, s, g, park, fakeHash);
                        startsWhenDone = RwtHashKeyMigration.RunAtBoot("26.12.9.1");
                    });
                }
                finally { Master.UsersPath = u0; Master.SavesPath = s0; Master.GuildsPath = g0; }
                bool keyed = RwtHashKeyMigration.RwtKeysByHash;
                bool ok = untouched && startsWhenDone && startsWithOld == !keyed;
                return (ok, $"this RWT keys by hash {keyed}: starts with old names {startsWithOld}, files untouched {untouched}, starts once renamed {startsWhenDone}");
            });

            Check("RWT files: at boot, saves are renamed only on an RWT that finds them by hash (26.11.21.1 on), with that RWT's own hash", () =>
            {
                string version = typeof(UserFile).Assembly.GetType("RTShared.Misc.CommonValues")?.GetField("ExecutableVersion")?.GetRawConstantValue() as string;
                bool expectHash = Version.TryParse(version, out Version v) && v >= new Version(26, 11, 21, 1);
                string u0 = Master.UsersPath, s0 = Master.SavesPath, g0 = Master.GuildsPath, t0 = Master.SitesPath;
                bool booted = false, renamed = false, linked = false;
                try
                {
                    HashFiles((u, s, g, park) =>
                    {
                        string sites = Path.Combine(Path.GetDirectoryName(u), "Sites");
                        Directory.CreateDirectory(sites);
                        File.WriteAllText(Path.Combine(sites, "12.json"), "{\"Tile\":12,\"Username\":\"alice\",\"GuildName\":\"Smiths\"}");
                        Master.UsersPath = u; Master.SavesPath = s; Master.GuildsPath = g; Master.SitesPath = sites;
                        booted = RwtHashKeyMigration.RunAtBoot(version ?? "", park);
                        renamed = File.Exists(Path.Combine(s, "HA.json"));
                        linked = File.ReadAllText(Path.Combine(sites, "12.json")).Contains("GuildHash");
                    });
                }
                finally { Master.UsersPath = u0; Master.SavesPath = s0; Master.GuildsPath = g0; Master.SitesPath = t0; }
                Func<string, string> hasher = RwtHashKeyMigration.RwtHasher();
                string sha = BitConverter.ToString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes("Smiths"))).Replace("-", "");
                bool hashOk = !expectHash || hasher?.Invoke("Smiths") == sha;
                bool expectLinks = Patch_GuildManagerH_NoGuild.UpstreamLookup() != null;
                bool ok = booted && renamed == expectHash && RwtHashKeyMigration.RwtKeysByHash == expectHash && hashOk
                       && linked == expectLinks && RwtHashKeyMigration.RwtGuildLinksByHash == expectLinks;
                return (ok, $"RWT {version ?? "?"}: keys by hash {RwtHashKeyMigration.RwtKeysByHash}, renamed at boot {renamed}, boot ok {booted}, RWT hash matches {hashOk}, finds guilds by player hash {expectLinks}, links detected {RwtHashKeyMigration.RwtGuildLinksByHash} and set at boot {linked}");
            });
#endif

            Check("Saves: a player's upload replaces the save in one step, and no temp file is left behind", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "kmh-selftest-saves-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                try
                {
                    string save = Path.Combine(dir, "HA.mpsave");
                    File.WriteAllBytes(save, new byte[] { 1, 2, 3 });
                    KmhPlayerSaves.WriteAtomically(save, new byte[] { 9, 8 });
                    bool replaced = File.ReadAllBytes(save).SequenceEqual(new byte[] { 9, 8 });
                    bool clean = Directory.GetFiles(dir).Length == 1;
                    bool live = true;
                    string detail = "";
#if RWT_RT
                    // Boot's PatchAll takes only annotated classes; the runner never boots, so the class is applied here.
                    var h = new HarmonyLib.Harmony("kmh.selftest.atomic-saves");
                    string s0 = Master.SavesPath;
                    try
                    {
                        MethodBase receive = Patch_PM_Saves_ReceiveSave.Target();
                        Type pktType = HarmonyLib.AccessTools.TypeByName("RTNetwork.Packets.PKT_Save");
                        Type common = HarmonyLib.AccessTools.TypeByName("RTShared.Misc.CommonValues");
                        object fmt = common == null ? null : (HarmonyLib.AccessTools.Field(common, "DefaultSaveFormat")?.GetValue(null) ?? HarmonyLib.AccessTools.Property(common, "DefaultSaveFormat")?.GetValue(null) ?? HarmonyLib.AccessTools.Field(common, "DefaultFileFormat")?.GetValue(null));
                        if (receive == null || pktType == null || fmt == null) return (false, $"RWT shapes: receive {receive != null}, packet {pktType != null}, format {fmt != null}");
                        bool atBoot = HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(Patch_PM_Saves_ReceiveSave));
                        int before = Patch_PM_Saves_ReceiveSave.Replaced;
                        h.CreateClassProcessor(typeof(Patch_PM_Saves_ReceiveSave)).Patch();
                        bool swapped = Patch_PM_Saves_ReceiveSave.Replaced > before;
                        // RWT's console printer is set up by its own boot, which the runner never does.
                        MethodInfo print = HarmonyLib.AccessTools.Method(HarmonyLib.AccessTools.TypeByName("RTShared.Misc.Printer"), "Message");
                        if (print != null) h.Patch(print, prefix: new HarmonyLib.HarmonyMethod(typeof(KmhRwtLoginGuardSelfTest).GetMethod(nameof(SkipRwtPrint), BindingFlags.NonPublic | BindingFlags.Static)));
                        var c = new ServerClient(null, null, createListener: false);
                        var user = new UserFile { Username = "selftest_upload" };
                        HarmonyLib.Traverse.Create(user).Property("Hash").SetValue("HSELFTESTUPLOAD");
                        c.GetData<UserFile>(user);
                        object pkt = Activator.CreateInstance(pktType);
                        if (KmhSplitSaves.Active)
                        {
                            object part = Activator.CreateInstance(HarmonyLib.AccessTools.TypeByName("RTNetwork.Packets.PlayerSavePart"));
                            HarmonyLib.Traverse.Create(part).Property("FileBytes").SetValue(new byte[] { 7, 7, 7 });
                            HarmonyLib.Traverse.Create(part).Property("IsLastPart").SetValue(true);
                            HarmonyLib.Traverse.Create(pkt).Property("PSavePart").SetValue(part);
                        }
                        else HarmonyLib.Traverse.Create(pkt).Property("FileBytes").SetValue(new byte[] { 7, 7, 7 });
                        Master.SavesPath = dir;
                        DateTime asked = DateTime.UtcNow;
                        receive.Invoke(null, new object[] { c, pkt });
                        string written = Patch_PM_Transfers_Journal.SavePath(c);
                        bool arrived = written != null && File.Exists(written) && File.ReadAllBytes(written).SequenceEqual(new byte[] { 7, 7, 7 });
                        bool noTemp = !Directory.GetFiles(dir).Any(f => f.EndsWith(".kmh-upload", StringComparison.Ordinal));
                        bool noted = KmhPlayerSaves.UploadedSince("selftest_upload", asked);
                        // Only an upload that reached the disk backs a transfer confirmation.
                        var unwritten = new ServerClient(null, null, createListener: false);
                        unwritten.GetData<UserFile>(new UserFile { Username = "selftest_upload" });
                        typeof(Patch_PM_Saves_ReceiveSave).GetMethod("Postfix", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { unwritten, new object[] { unwritten, pkt } });
                        bool backs = Features.Transfers.KmhRwtTransfers.SavedAt(c) > 0 && Features.Transfers.KmhRwtTransfers.SavedAt(unwritten) == 0;
                        // A newer upload that fails leaves none backing it, though an older one landed; the same bytes again, as a paused game saves, land and back.
                        Master.SavesPath = Path.Combine(dir, "missing");
                        bool threw = false;
                        try { receive.Invoke(null, new object[] { c, pkt }); }
                        catch (TargetInvocationException) { threw = true; }
                        bool failedBacksNone = threw && Features.Transfers.KmhRwtTransfers.SavedAt(c) == 0;
                        Master.SavesPath = dir;
                        receive.Invoke(null, new object[] { c, pkt });
                        bool sameAgain = Features.Transfers.KmhRwtTransfers.SavedAt(c) > 0 && File.ReadAllBytes(written).SequenceEqual(new byte[] { 7, 7, 7 });
                        live = atBoot && swapped && arrived && noTemp && noted && backs && failedBacksNone && sameAgain;
                        detail = $"; applied at boot={atBoot}, RWT's write swapped={swapped}, upload landed={arrived} as {Path.GetFileName(written ?? "?")}, no temp left={noTemp}, upload noted for the stop={noted}, "
                               + $"only a landed upload backs a transfer confirmation={backs}, a failed newer upload unbacks the older one={failedBacksNone}, the same save again backs={sameAgain}";
                    }
                    catch (TargetInvocationException e) { return (false, $"RWT threw {e.InnerException?.GetType().Name}: {e.InnerException?.Message} at {string.Join(" < ", (e.InnerException?.StackTrace ?? "").Split((char)10).Take(3).Select(l => l.Trim()))}"); }
                    finally { Master.SavesPath = s0; h.UnpatchAll(h.Id); }
#endif
                    return (replaced && clean && live, $"replaced={replaced}, only the save left={clean}" + detail);
                }
                finally { Directory.Delete(dir, true); }
            });

#if RWT_RT
            Check("Saves: a save in either of RWT's forms is carried over to the one this RWT reads, the newer one wins, and an upload cut off half-way neither counts as a save nor blocks the next", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "kmh-selftest-carry-" + Guid.NewGuid().ToString("N")), s0 = Master.SavesPath;
                Directory.CreateDirectory(dir);
                try
                {
                    Master.SavesPath = dir;
                    var c = new ServerClient(null, null, createListener: false);
                    var user = new UserFile { Username = "selftest_carry" };
                    HarmonyLib.Traverse.Create(user).Property("Hash").SetValue("HCARRY");
                    c.GetData<UserFile>(user);
                    string plain = Path.Combine(dir, "HCARRY" + KmhSplitSaves.Plain), packed = Path.Combine(dir, "HCARRY" + KmhSplitSaves.Packed), temp = Path.Combine(dir, "HCARRY" + KmhSplitSaves.Temp);
                    byte[] one = System.Text.Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?><savegame>" + new string('a', 5000) + "</savegame>"), two = System.Text.Encoding.UTF8.GetBytes("<savegame>two</savegame>");
                    byte[] zipped;
                    using (var m = new MemoryStream()) { using (var z = new System.IO.Compression.GZipStream(m, System.IO.Compression.CompressionMode.Compress)) z.Write(one, 0, one.Length); zipped = m.ToArray(); }
                    bool forms = new[] { one, zipped, KmhSplitSaves.Pack(one), KmhSplitSaves.Pack(zipped) }.All(b => KmhSplitSaves.Unpack(b)?.SequenceEqual(one) == true)
                              && KmhSplitSaves.Unpack(new byte[] { 1, 2, 3 }) == null && KmhSplitSaves.Unpack(new byte[] { 0xc9, 0, 0 }) == null;
                    bool active = KmhSplitSaves.Active;
                    string from = active ? packed : plain, to = active ? plain : packed;
                    byte[] Written() => active ? File.ReadAllBytes(to) : KmhSplitSaves.Unpack(File.ReadAllBytes(to));
                    File.WriteAllBytes(from, active ? KmhSplitSaves.Pack(one) : one);
                    bool carried = KmhSplitSaves.Ready(c) && Written().SequenceEqual(one) && File.Exists(from);
                    File.WriteAllBytes(from, active ? KmhSplitSaves.Pack(two) : two);
                    File.SetLastWriteTimeUtc(from, DateTime.UtcNow.AddHours(-1));
                    bool olderLeft = KmhSplitSaves.Ready(c) && Written().SequenceEqual(one);
                    File.SetLastWriteTimeUtc(from, DateTime.UtcNow.AddHours(1));
                    bool newerWins = KmhSplitSaves.Ready(c) && Written().SequenceEqual(two);
                    File.Delete(from); File.Delete(to);
                    File.WriteAllBytes(from, new byte[] { 1, 2, 3 });
                    bool unreadable = !KmhSplitSaves.Ready(c) && !File.Exists(to);
                    File.Delete(from);
                    bool cut = true;
                    if (active)
                    {
                        var stream = typeof(ServerClient).GetField("FStream");
                        var open = File.OpenWrite(temp);
                        stream.SetValue(c, open);
                        KmhSplitSaves.Left(c);
                        bool closed = stream.GetValue(c) == null && !File.Exists(temp);
                        File.WriteAllBytes(temp, two);
                        cut = closed && !KmhSplitSaves.Has(c) && !File.Exists(temp);
                        File.WriteAllBytes(plain, two);
                        cut = cut && KmhSplitSaves.Has(c);
                    }
                    bool temps = !Directory.GetFiles(dir).Any(f => f.EndsWith(".kmh-upload", StringComparison.Ordinal));
                    return (forms && carried && olderLeft && newerWins && unreadable && cut && temps,
                            $"RWT reads {(active ? "plain" : "packed")}; all forms read {forms}, carried over {carried}, older one left {olderLeft}, newer one wins {newerWins}, unreadable refused {unreadable}, cut-off upload cleared {cut}, no temp left {temps}");
                }
                finally { Master.SavesPath = s0; Directory.Delete(dir, true); }
            });

            Check("Password: the server password goes along to the file a newer RWT reads, once, and never over one that is there", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "kmh-selftest-password-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                try
                {
                    string now = Path.Combine(dir, "PasswordConfig.bin");
                    File.WriteAllText(Path.Combine(dir, "PasswordConfig.json"), "{\"Password\":\"HASHED\"}");
                    KmhSplitSaves.KeepPassword(dir);
                    bool renamed = HarmonyLib.AccessTools.Property(HarmonyLib.AccessTools.TypeByName("RTServer.Files.FL_PasswordConfig"), "File") != null;
                    bool ok = File.Exists(now) == renamed;
                    if (renamed)
                    {
                        Type file = HarmonyLib.AccessTools.TypeByName("RTServer.Files.FL_PasswordConfig");
                        object read = Newtonsoft.Json.JsonConvert.DeserializeObject(File.ReadAllText(now), file);
                        ok = HarmonyLib.Traverse.Create(read).Property("File").Property("HashedPassword").GetValue() as string == "HASHED";
                        File.WriteAllText(now, "{}");
                        KmhSplitSaves.KeepPassword(dir);
                        ok = ok && File.ReadAllText(now) == "{}";
                    }
                    return (ok, renamed ? "carried over as this RWT reads it" : "this RWT still reads the old file");
                }
                finally { Directory.Delete(dir, true); }
            });

            Check("RWT fixes: every part takes hold on the releases they were written for, and none on another", () =>
            {
                bool fits = KmhRwtFixes.Fits("26.11.21.1") && KmhRwtFixes.Fits("26.12.24.1") && KmhRwtFixes.Fits("26.12.31.1") && !KmhRwtFixes.Fits("26.10.15.1") && !KmhRwtFixes.Fits("27.1.2.1") && !KmhRwtFixes.Fits("");
                if (!KmhRwtFixes.Fits(RwtCompat.ExecutableVersion)) return (fits, $"not for RWT {RwtCompat.ExecutableVersion}");
                Type fixes = KmhRwtFixes.Load().GetType("KMHServerAddon.RwtFixes.Fixes");
                string said = "";
                try { fixes.GetMethod("Install").Invoke(null, new object[] { (Action<string>)(s => said += s) }); }
                finally { (fixes.GetField("H", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null) as HarmonyLib.Harmony)?.UnpatchAll("knappe.kmh.rwtfixes"); }
                return (fits && said.Contains("parts on") && !said.Contains("off:"), said);
            });
#endif

            Check("Shutdown: every logged-in player is asked to save, and the stop waits only until each has uploaded or left", () =>
            {
                ServerClient Fake(string name)
                {
                    var c = new ServerClient(null, null, createListener: false);
                    if (name != null) c.GetData<UserFile>(new UserFile { Username = name });
                    return c;
                }
                ServerClient saver = Fake("selftest_save_a"), leaver = Fake("selftest_save_b"), scanner = Fake(null);
                var asked = new List<ServerClient>();
                try
                {
                    foreach (ServerClient c in new[] { saver, leaver, scanner }) Network.ServerClients.TryAdd(c, -1);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var result = KmhPlayerSaves.SaveAllBeforeStop(TimeSpan.FromSeconds(10), c =>
                    {
                        lock (asked) asked.Add(c);
                        if (c == saver) KmhPlayerSaves.NoteUpload("selftest_save_a");
                        else System.Threading.Tasks.Task.Delay(300).ContinueWith(t => Network.ServerClients.TryRemove(leaver, out _));
                        return true;
                    });
                    double took = sw.Elapsed.TotalSeconds;
                    bool packet = true;
#if RWT_RT
                    object pkt = KmhPlayerSaves.ForceSavePacket();
                    packet = pkt != null && HarmonyLib.AccessTools.Property(pkt.GetType(), "Mode")?.GetValue(pkt)?.ToString() == "ForceSave";
#endif
                    bool ok = asked.Count == 2 && !asked.Contains(scanner) && result.Asked == 2 && result.Saved == 1 && took < 5 && packet;
                    return (ok, $"asked {asked.Count} (unlogged asked={asked.Contains(scanner)}), saved {result.Saved} of {result.Asked}, waited {took:0.0}s of 10; RWT force-save packet built={packet}");
                }
                finally { foreach (ServerClient c in new[] { saver, leaver, scanner }) Network.ServerClients.TryRemove(c, out _); }
            });

            Check("Large packets: RWT's 16 MiB cap is widened below 64 MiB only for a logged-in player whose client reads large packets, and nothing over 1 MiB is read before login", () =>
            {
                const int M = 1024 * 1024;
                bool matrix = Patch_Network_LargePackets.Allows(20 * M, true, true) && Patch_Network_LargePackets.Allows(64 * M - 1, true, true)
                           && !Patch_Network_LargePackets.Allows(20 * M, false, true) && Patch_Network_LargePackets.Allows(20 * M, true, false) == Patch_Network_LargePackets.OwnCap > 20 * M
                           && !Patch_Network_LargePackets.Allows(40 * M, true, false)
                           && !Patch_Network_LargePackets.Allows(64 * M, true, true) && !Patch_Network_LargePackets.Allows(16 * M - 1, true, true)
                           && Patch_Network_LargePackets.RefusedBeforeLogin(M + 1, false) && !Patch_Network_LargePackets.RefusedBeforeLogin(M, false)
                           && !Patch_Network_LargePackets.RefusedBeforeLogin(8 * M, true);
                bool live = true;
                string detail = "";
#if RWT_RT
                var h = new HarmonyLib.Harmony("kmh.selftest.large-packets");
                try
                {
                    var c = new ServerClient(null, null, createListener: false);
                    c.GetData<UserFile>(new UserFile { Username = "selftest_large" });
                    SubProtocol.KmhHandshakeHandler.StoreClientCaps(c, new[] { SubProtocol.KmhClientCapabilities.LargePackets });
                    bool atBoot = HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(Patch_Network_LargePackets)) && HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(Patch_Listener_LongWrite));
                    h.CreateClassProcessor(typeof(Patch_Network_LargePackets)).Patch();
                    h.CreateClassProcessor(typeof(Patch_Listener_LongWrite)).Patch();
                    MethodBase check = Patch_Network_LargePackets.Target(), write = Patch_Listener_LongWrite.Target();
                    object answer = check?.Invoke(null, new object[] { c, BitConverter.GetBytes(20 * M) });
                    object small = check?.Invoke(null, new object[] { c, BitConverter.GetBytes(M) });
                    var stranger = new ServerClient(null, null, createListener: false);
                    object early = check?.Invoke(null, new object[] { stranger, BitConverter.GetBytes(2 * M) });
                    object earlySmall = check?.Invoke(null, new object[] { stranger, BitConverter.GetBytes(64 * 1024) });
                    bool keepAlive = write != null && HarmonyLib.Harmony.GetPatchInfo(write)?.Postfixes.Any(p => p.PatchMethod.DeclaringType == typeof(Patch_Listener_LongWrite)) == true;
                    live = answer is true && small is true && early is false && earlySmall is true && atBoot && keepAlive;
                    detail = $"; RWT's check lets a 20 MiB save through={answer} and a small packet={small}, before login 2 MiB={early} and 64 KiB={earlySmall}, applied at boot={atBoot}, long writes keep the link alive={keepAlive}";
                }
                catch (TargetInvocationException e) { return (false, $"RWT threw {e.InnerException?.GetType().Name}: {e.InnerException?.Message}"); }
                finally { Patch_Network_LargePackets.ReleaseMine(); h.UnpatchAll(h.Id); }
#endif
                return (matrix && live, $"rules hold={matrix}" + detail);
            });

#if RWT_RT
            Check("Connections: a link silent for 90 s mid-packet ends, and a lookup by name takes the newest live session, not one being replaced", () =>
            {
                var h = new HarmonyLib.Harmony("kmh.selftest.dead-links");
                ServerClient Fake(string name, int id)
                {
                    var c = new ServerClient(null, null, createListener: false);
                    c.GetData<UserFile>(new UserFile { Username = name });
                    HarmonyLib.Traverse.Create(c).Property("ID").SetValue(id);
                    return c;
                }
                ServerClient older = Fake("selftest_twice", 5), newer = Fake("selftest_twice", 9);
                try
                {
                    using var tcp = new System.Net.Sockets.TcpClient();
                    Patch_Listener_DeadLinks.Arm(tcp);
                    bool timeout = tcp.ReceiveTimeout == Patch_Listener_DeadLinks.DeadLinkMs;
                    bool keepAlive = (int)tcp.Client.GetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.KeepAlive) != 0;
                    bool hooked = Patch_Listener_DeadLinks.Target() != null && HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(Patch_Listener_DeadLinks));
                    h.CreateClassProcessor(typeof(Patch_ServerNetwork_SkipUnloggedPeers)).Patch();
                    foreach (ServerClient c in new[] { older, newer }) Network.ServerClients.TryAdd(c, -1);
                    MethodBase list = Patch_ServerNetwork_SkipUnloggedPeers.Target();
                    object found = HarmonyLib.AccessTools.Method(list.DeclaringType, "GetConnectedClientFromUsername").Invoke(null, new object[] { "selftest_twice" });
                    bool newest = ReferenceEquals(found, newer);
                    return (timeout && keepAlive && hooked && newest, $"receive timeout {tcp.ReceiveTimeout} ms, keepalive {keepAlive}, armed on every RWT connection {hooked}, lookup took the newest session {newest}");
                }
                catch (TargetInvocationException e) { return (false, $"RWT threw {e.InnerException?.GetType().Name}: {e.InnerException?.Message}"); }
                finally
                {
                    foreach (ServerClient c in new[] { older, newer }) Network.ServerClients.TryRemove(c, out _);
                    h.UnpatchAll(h.Id);
                }
            });

            Check("Joins: the thread pool keeps a worker ready for every player RWT allows plus headroom, so no join waits for .NET to add one", () =>
            {
                int players = KmhThreadPool.ConfiguredPlayers();
                bool rules = KmhThreadPool.WorkersFor(150) == 214 && KmhThreadPool.WorkersFor(0) == KmhThreadPool.Floor && KmhThreadPool.WorkersFor(5000) == KmhThreadPool.Ceiling;
                MethodInfo reserve = typeof(KmhThreadPool).GetMethod(nameof(KmhThreadPool.Reserve), BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo invoke = typeof(MethodBase).GetMethod(nameof(MethodBase.Invoke), new[] { typeof(object), typeof(object[]) });
                var boot = HarmonyLib.PatchProcessor.GetOriginalInstructions(typeof(Main_).GetMethod(nameof(Main_.RunAndStartServer)));
                int r = boot.FindIndex(ci => ci.opcode == System.Reflection.Emit.OpCodes.Call && Equals(ci.operand, reserve));
                int main = boot.FindIndex(ci => (ci.opcode == System.Reflection.Emit.OpCodes.Callvirt || ci.opcode == System.Reflection.Emit.OpCodes.Call) && Equals(ci.operand, invoke));
                bool beforeMain = r >= 0 && main > r;
                System.Threading.ThreadPool.GetMinThreads(out int w0, out int io0);
                KmhThreadPool.Reserve(players);
                System.Threading.ThreadPool.GetMinThreads(out int workers, out _);
                bool ready = workers >= KmhThreadPool.WorkersFor(players);
                if (workers != w0) System.Threading.ThreadPool.SetMinThreads(w0, io0);
                return (rules && beforeMain && ready, $"rules hold={rules}; reserved before RWT's Main starts={beforeMain}; {workers} ready workers for up to {players} players (needs {KmhThreadPool.WorkersFor(players)})");
            });

            Check("Colony Nexus deliveries: a lookup by name skips a closing session and takes the newest live one", () =>
            {
                ServerClient Fake(int id, bool closing)
                {
                    var c = new ServerClient(null, null, createListener: false);
                    HarmonyLib.Traverse.Create(c).Property("IsVerified").SetValue(true);
                    c.GetData<UserFile>(new UserFile { Username = "selftest_deliver" });
                    HarmonyLib.Traverse.Create(c).Property("ID").SetValue(id);
                    if (closing)
                    {
                        object l = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Listener));
                        HarmonyLib.Traverse.Create(l).Property("IsDisconnecting").SetValue(true);
                        HarmonyLib.Traverse.Create(c).Property("Listener").SetValue(l);
                    }
                    return c;
                }
                ServerClient older = Fake(5, false), newer = Fake(9, false), closing = Fake(12, true);
                bool closingSeen = Patch_ServerNetwork_SkipUnloggedPeers.Leaving(closing);
                ServerClient a = SubProtocol.KmhRouter.Newest(new[] { older, newer, closing }, "SELFTEST_deliver");
                ServerClient b = SubProtocol.KmhRouter.Newest(new[] { closing, newer, older }, "selftest_deliver");
                bool newest = ReferenceEquals(a, newer) && ReferenceEquals(b, newer);
                return (closingSeen && newest, $"closing session recognised={closingSeen}, newest live session picked in either order={newest}");
            });

            Check("Map objects: adding on a tile that already has a record, or removing one that is gone, keeps the player connected and changes nothing", () =>

            {
                Type mgr = Patch_PM_WorldObject_Steps.Manager;
                Type fileType = RwtFile("FL_WorldObject");
                Type pktType = HarmonyLib.AccessTools.TypeByName("RTNetwork.Packets.PKT_WorldObject");
                Type common = HarmonyLib.AccessTools.TypeByName("RTShared.Misc.CommonValues");
                PropertyInfo dirProp = HarmonyLib.AccessTools.Property(typeof(Master), "WorldObjectsPath");
                object fmt = common == null ? null : (HarmonyLib.AccessTools.Field(common, "DefaultSaveFormat")?.GetValue(null) ?? HarmonyLib.AccessTools.Property(common, "DefaultSaveFormat")?.GetValue(null) ?? HarmonyLib.AccessTools.Field(common, "DefaultFileFormat")?.GetValue(null));
                MethodInfo add = mgr == null ? null : HarmonyLib.AccessTools.Method(mgr, "AddWorldObject");
                MethodInfo remove = mgr == null ? null : HarmonyLib.AccessTools.Method(mgr, "RemoveWorldObject");
                if (fileType == null || pktType == null || dirProp == null || fmt == null || add == null || remove == null)
                    return (false, $"RWT shapes: record {fileType != null}, packet {pktType != null}, folder {dirProp != null}, format {fmt != null}, add {add != null}, remove {remove != null}");
                var c = new ServerClient(null, null, createListener: false);
                c.GetData<UserFile>(new UserFile { Username = "selftest_wo" });
                string dir = Path.Combine(Path.GetTempPath(), "kmh-selftest-wo-" + Guid.NewGuid().ToString("N")), d0 = (string)dirProp.GetValue(null);
                Directory.CreateDirectory(dir);
                int kept0 = Patch_ResponseShortcut_NoWorldObjectKick.Kept;
                var h = new HarmonyLib.Harmony("kmh.selftest.world-objects");
                try
                {
                    bool atBoot = HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(Patch_PM_WorldObject_Steps)) && HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(Patch_ResponseShortcut_NoWorldObjectKick));
                    if (!atBoot) return (false, "the map-object guards are not annotated, so boot would not apply them");
                    h.CreateClassProcessor(typeof(Patch_PM_WorldObject_Steps)).Patch();
                    h.CreateClassProcessor(typeof(Patch_ResponseShortcut_NoWorldObjectKick)).Patch();
                    dirProp.SetValue(null, dir);
                    object held = Activator.CreateInstance(fileType), gone = Activator.CreateInstance(fileType);
                    HarmonyLib.Traverse.Create(held).Property("Tile").SetValue(101);
                    HarmonyLib.Traverse.Create(gone).Property("Tile").SetValue(102);
                    string heldPath = Path.Combine(dir, "101" + fmt);
                    File.WriteAllText(heldPath, "{\"Tile\":101,\"Owner\":\"someone\"}");
                    object pkt = Activator.CreateInstance(pktType);
                    HarmonyLib.Traverse.Create(pkt).Property("WorldObject").SetValue(gone);
                    string thrown = null;
                    try
                    {
                        add.Invoke(null, new object[] { c, null, held });
                        remove.Invoke(null, new object[] { c, pkt });
                    }
                    catch (TargetInvocationException e) { thrown = e.InnerException?.GetType().Name; }
                    bool untouched = File.ReadAllText(heldPath).Contains("someone") && Directory.GetFiles(dir).Length == 1;
                    int kept = Patch_ResponseShortcut_NoWorldObjectKick.Kept - kept0;
                    // RWT 26.12.31.1 no longer kicks for removing one that is gone.
                    int kicks = new[] { add, remove }.Count(m => HarmonyLib.PatchProcessor.ReadMethodBody(m).Any(i => i.Value is MethodInfo g && g.Name == "SendIllegalPacket"));
                    bool cleared = Patch_PM_WorldObject_Steps.Step == null;
                    return (thrown == null && untouched && kept == kicks && kicks > 0 && cleared, $"kicked by {thrown ?? "nothing"}, held record untouched {untouched}, kicks turned into notes {kept} of {kicks}, step cleared after {cleared}");
                }
                finally { h.UnpatchAll(h.Id); dirProp.SetValue(null, d0); Directory.Delete(dir, true); }
            });

            Check("Transfers: the manifest digest is byte for byte the client's, so an acknowledgement names the transfer it answers", () =>
            {
                string a = Features.Transfers.KmhRwtTransfers.ManifestHash(new[] { "Silver x120", "MealSimple x10 (Zoë)" }, new[] { "Ada" });
                string empty = Features.Transfers.KmhRwtTransfers.ManifestHash(new string[0], new string[0]);
                string moved = Features.Transfers.KmhRwtTransfers.ManifestHash(new[] { "Silver x120" }, new[] { "MealSimple x10 (Zoë)", "Ada" });
                bool ok = a == "97ff9d98d2d325ccac1a145db486301b" && empty == "59a9c6d7704ce9dd1c521fb0a0d56350" && moved == "3bdd0ad04fe649a0a887c12f58fc3f01";
                return (ok, $"two things one pawn {a}, empty {empty}, a thing moved to pawns {moved}");
            });

            Check("Transfers: a relayed gift stays owed until it is placed or returned, a closed record no longer matches, old closed records go after a week, open ones without their things after a month, and a record holding things stays, even over the size limit", () =>
            {
                var T = typeof(Features.Transfers.KmhRwtTransfers);
                long now = DateTime.UtcNow.Ticks;
                Features.Transfers.KmhRwtTransfers.ResetForTest();
                Features.Transfers.KmhRwtTransfers.NowForTest = () => now;
                try
                {
                    Features.Transfers.KmhRwtTransfers.Open("gift", "selftest_a", "selftest_c", "h0", 1, 0, new byte[] { 4 }, Features.Transfers.KmhRwtTransfers.Undelivered);
                    Features.Transfers.KmhRwtTransfers.Open("gift", "selftest_a", "selftest_c", "h4", 1, 0, new byte[] { 5 }, Features.Transfers.KmhRwtTransfers.Relayed);
                    Features.Transfers.KmhRwtTransfers.Move(x => x.Hash == "h4", Features.Transfers.KmhRwtTransfers.Undelivered, false);
                    Features.Transfers.KmhRwtTransfers.Open("gift", "selftest_a", "selftest_c", "h5", 1, 0, new byte[] { 6 }, Features.Transfers.KmhRwtTransfers.Undelivered);
                    Features.Transfers.KmhRwtTransfers.Move(x => x.Hash == "h5", Features.Transfers.KmhRwtTransfers.Undelivered, false, x => x.Offered = null);
                    var gift =Features.Transfers.KmhRwtTransfers.Open("gift", "selftest_a", "selftest_b", "h1", 2, 0, new byte[] { 1, 2, 3 }, Features.Transfers.KmhRwtTransfers.Relayed);
                    bool owed = Features.Transfers.KmhRwtTransfers.IsOwedGift(gift) && Features.Transfers.KmhRwtTransfers.Take(x => x.To == "selftest_b").Count == 1;
                    var placed = Features.Transfers.KmhRwtTransfers.Move(x => x.Hash == "h1", Features.Transfers.KmhRwtTransfers.Placed, true);
                    bool closed = placed != null && placed.Payload == null && Features.Transfers.KmhRwtTransfers.Take(x => x.Hash == "h1").Count == 0
                                  && Features.Transfers.KmhRwtTransfers.Move(x => x.Hash == "h1", Features.Transfers.KmhRwtTransfers.Returned, true) == null;
                    now += TimeSpan.FromDays(8).Ticks;
                    Features.Transfers.KmhRwtTransfers.Open("trade", "selftest_a", "selftest_b", "h2", 1, 0, null, Features.Transfers.KmhRwtTransfers.Asked);
                    Features.Transfers.KmhRwtTransfers.Open("trade", "selftest_a", "selftest_b", "h6", 1, 0, new byte[] { 7, 8 }, Features.Transfers.KmhRwtTransfers.Asked);
                    bool pruned = Features.Transfers.KmhRwtTransfers.Count(x => x.Hash == "h1") == 0 && Features.Transfers.KmhRwtTransfers.Count(x => x.Hash == "h2") == 1;
                    now += TimeSpan.FromDays(31).Ticks;
                    // Over the limit nothing holding things is dropped to make room: new ones are refused instead.
                    Features.Transfers.KmhRwtTransfers.CapForTest = 4;
                    Features.Transfers.KmhRwtTransfers.Open("trade", "selftest_a", "selftest_b", "h3", 1, 0, null, Features.Transfers.KmhRwtTransfers.Asked);
                    bool owedKept = Features.Transfers.KmhRwtTransfers.Count(x => x.Hash == "h0" && x.Payload != null) == 1 && Features.Transfers.KmhRwtTransfers.Count(x => x.Hash == "h2") == 0
                                    && Features.Transfers.KmhRwtTransfers.Count(x => x.Hash == "h6" && x.Payload != null) == 1
                                    && Features.Transfers.KmhRwtTransfers.Count(x => (x.Hash == "h4" || x.Hash == "h5") && x.Payload != null) == 2
                                    && !Features.Transfers.KmhRwtTransfers.HasRoomFor("selftest_d", 1);
                    Features.Transfers.KmhRwtTransfers.CapForTest = 0;
                    // Never sent to a receiver who stayed away a month: back to its sender. Once sent, or of unknown history, it may be in their save, so it waits.
                    bool sentBack = Features.Transfers.KmhRwtTransfers.Count(x => x.Hash == "h0" && x.To == "selftest_a" && x.ToSender && x.State == Features.Transfers.KmhRwtTransfers.Undelivered) == 1
                                    && Features.Transfers.KmhRwtTransfers.Count(x => (x.Hash == "h4" || x.Hash == "h5") && x.To == "selftest_c" && !x.ToSender && x.Payload != null) == 2;
                    // Room is counted as stored: all of it, and a quarter of it for one sender.
                    Features.Transfers.KmhRwtTransfers.Open("gift", "selftest_e", "selftest_f", "h7", 1, 0, new byte[3000], Features.Transfers.KmhRwtTransfers.Relayed);
                    Features.Transfers.KmhRwtTransfers.CapForTest = Features.Transfers.KmhRwtTransfers.StoredBytes() + 400;
                    bool room = Features.Transfers.KmhRwtTransfers.HasRoomFor("selftest_d", 300) && !Features.Transfers.KmhRwtTransfers.HasRoomFor("selftest_d", 303)
                                && !Features.Transfers.KmhRwtTransfers.HasRoomFor("selftest_e", 3);
                    Features.Transfers.KmhRwtTransfers.CapForTest = 0;
                    return (owed && closed && pruned && owedKept && sentBack && room, $"owed while relayed {owed}, closed once placed {closed}, week-old closed record pruned {pruned}, month-old empty trade pruned, records holding things kept over the limit and new ones refused {owedKept}, never-offered gift back to its sender, offered ones wait {sentBack}, room counted in total and per sender {room}");
                }
                finally { Features.Transfers.KmhRwtTransfers.NowForTest = null; Features.Transfers.KmhRwtTransfers.ResetForTest(); }
            });

            Check("Transfers: `kmh inspect transfers` lists every unsettled record, market ones included, and no settled one", () =>
            {
                Features.Transfers.KmhRwtTransfers.ResetForTest();
                try
                {
                    Features.Transfers.KmhRwtTransfers.Open("gift", "selftest_a", "selftest_b", "i1", 2, 1, new byte[] { 1 }, Features.Transfers.KmhRwtTransfers.Relayed);
                    Features.Transfers.KmhRwtTransfers.Open(Features.Transfers.KmhRwtTransfers.MarketPay, "selftest_c", "selftest_d", "i2", 1, 0, null,
                                                            Features.Transfers.KmhRwtTransfers.AwaitingSave, silver: 300);
                    Features.Transfers.KmhRwtTransfers.Open("gift", "selftest_a", "selftest_e", "i3", 1, 0, null, Features.Transfers.KmhRwtTransfers.Placed);
                    var lines = new List<string>();
                    AdminCommands.KmhServerCommands.Dispatch(new[] { "inspect", "transfers" }, true, "selftest", lines.Add);
                    string said = string.Join(" | ", lines);
                    // Setup reads the same file with the server stopped.
                    int onDisk = Features.Transfers.KmhRwtTransfers.UnsettledIn(Path.GetDirectoryName(Persistence.KmhDataPaths.Folder));
                    bool ok = said.Contains("(2 unsettled)") && said.Contains("gift relayed: selftest_a -> selftest_b, 2 stack(s), 1 pawn(s)")
                              && said.Contains("market-pay awaiting-save: selftest_c -> selftest_d") && !said.Contains("selftest_e") && onDisk == 2;
                    return (ok, $"{said} | setup reads {onDisk} from the folder");
                }
                finally { Features.Transfers.KmhRwtTransfers.ResetForTest(); }
            });

            Check("Transfers: undoing an update to a version before 1.4.0.1, or to no Colony Nexus, and installing one before 1.4.0.1 over it, stop while the journal holds an unsettled record unless told to; undoing one to 1.4.0.1, or an unfinished update, does not", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "kmh-selftest-rollback-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                try
                {
                    string journal = Path.Combine(dir, Persistence.KmhDataPaths.FolderName, "Transfers", "Rwt.json");
                    Directory.CreateDirectory(Path.GetDirectoryName(journal));
                    File.WriteAllText(journal, "{\"next\":3,\"transfers\":[{\"id\":\"t:1\",\"kind\":\"gift\",\"state\":\"relayed\"},{\"id\":\"t:2\",\"kind\":\"gift\",\"state\":\"placed\"}]}");
                    string replaced = Path.Combine(dir, "KMH-Data-Backups", ".setup", "update-selftest-replaced");
                    Directory.CreateDirectory(replaced);
                    File.WriteAllText(Path.Combine(replaced, "probe.txt"), "old");
                    string Undo(string from, bool complete, string answers)
                    {
                        var m = new Newtonsoft.Json.Linq.JObject { ["from"] = from, ["to"] = "1.4.0.1+rel-302", ["complete"] = complete,
                                                                    ["replaced_dir"] = "KMH-Data-Backups/.setup/update-selftest-replaced",
                                                                    ["data_backup"] = "KMH-Data-Backups/.setup/none.zip" };
                        File.WriteAllText(Path.Combine(dir, Setup.SetupBackup.MarkerName), m.ToString());
                        try { using (var io = new Setup.SetupIo(Newtonsoft.Json.Linq.JObject.Parse(answers), true)) return "exit " + Setup.SetupBackup.Rollback(dir, io, new Dictionary<string, string>()); }
                        catch (Setup.SetupAbort a) { return "stopped: " + a.Message; }
                    }
                    string held = Undo("1.4.0+rel-293", true, "{\"rollback\":{\"confirm\":true}}");
                    string told = Undo("1.4.0+rel-293", true, "{\"rollback\":{\"confirm\":false,\"unsettled\":true}}");
                    string same = Undo("1.4.0.1+rel-302", true, "{\"rollback\":{\"confirm\":false}}");
                    string unfinished = Undo("1.4.0+rel-293", false, "{\"rollback\":{\"confirm\":false}}");
                    string bare = Undo("none", true, "{\"rollback\":{\"confirm\":true}}");
                    string Install(string version, string answers)
                    {
                        try { using (var io = new Setup.SetupIo(Newtonsoft.Json.Linq.JObject.Parse(answers), true)) Setup.SetupBackup.StopIfUnsettled(dir, io, version, "update", "install it"); return "went on"; }
                        catch (Setup.SetupAbort a) { return "stopped: " + a.Message; }
                    }
                    string older = Install("1.4.0+rel-293", "{}"), olderTold = Install("1.4.0+rel-293", "{\"update\":{\"unsettled\":true}}"), newer = Install("1.4.0.1+rel-303", "{}");
                    bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Setup.SetupBackup", "Update").Contains("StopIfUnsettled");
                    bool ok = Features.Transfers.KmhRwtTransfers.UnsettledIn(dir) == 1 && held.StartsWith("stopped: Transfers are still unsettled", StringComparison.Ordinal)
                              && File.Exists(Path.Combine(replaced, "probe.txt")) && told == "exit 0" && same == "exit 0" && unfinished == "exit 0"
                              && bare.StartsWith("stopped: Transfers are still unsettled", StringComparison.Ordinal)
                              && older.StartsWith("stopped: Transfers are still unsettled. To install it anyway", StringComparison.Ordinal)
                              && olderTold == "went on" && newer == "went on" && wired;
                    return (ok, $"to 1.4.0: {held}; told to: {told}; to 1.4.0.1: {same}; unfinished: {unfinished}; to none: {bare}; install 1.4.0: {older}; told to: {olderTold}; install 1.4.0.1: {newer}; update wired: {wired}");
                }
                finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
            });

            Check("Transfers: a KMH-Data restore counts what is in flight now and what the backup still owes; it is not queued, nor applied at the next start, unless told drop-unsettled, which accepts only what was in flight when queued, and a start that refuses one admits nobody", () =>
            {
                string name = "20000101-000000-selftest-restore-" + Guid.NewGuid().ToString("N").Substring(0, 6);
                string backup = Path.Combine(Persistence.KmhDataPaths.BackupRoot, name);
                string journal = Path.Combine(backup, Path.GetRelativePath(Persistence.KmhDataPaths.Folder, Persistence.KmhDataPaths.RwtTransfersFile));
                string marker = Persistence.KmhDataPaths.RestoreRequestFile;
                string had = File.Exists(marker) ? File.ReadAllText(marker) : null;
                KmhReadyState was = KmhReadiness.State;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(journal));
                    var none = new HashSet<string>(StringComparer.Ordinal);
                    int empty = Persistence.KmhDataRestore.TransfersAtRisk(backup, none);
                    File.WriteAllText(journal, "{\"next\":3,\"transfers\":[{\"id\":\"t:1\",\"kind\":\"gift\",\"state\":\"relayed\"},{\"id\":\"t:2\",\"kind\":\"gift\",\"state\":\"placed\"}]}");
                    int owedThen = Persistence.KmhDataRestore.TransfersAtRisk(backup, none);
                    int stillOwed = Persistence.KmhDataRestore.TransfersAtRisk(backup, new HashSet<string>(new[] { "t:1" }, StringComparer.Ordinal));
                    int bothSides = Persistence.KmhDataRestore.TransfersAtRisk(backup, new HashSet<string>(new[] { "t:9" }, StringComparer.Ordinal));
                    bool refused = !Persistence.KmhDataRestore.Queue(name, false, out _, out string why, out int risk) && risk >= 1 && why.Contains("drop-unsettled") && !File.Exists(marker);
                    bool told = Persistence.KmhDataRestore.Queue(name, true, out _, out _, out _)
                                && Persistence.KmhDataRestore.ReadMarker(marker).Take(2).SequenceEqual(new[] { name, "drop-unsettled" })
                                && Persistence.KmhDataRestore.AcceptedIn(Persistence.KmhDataRestore.ReadMarker(marker)) is HashSet<string> took && took.Contains("t:1") && !took.Contains("t:2")
                                && Persistence.KmhDataBackup.IsPinned(name);
                    File.WriteAllText(marker, name);
                    Persistence.KmhDataRestore.ApplyPendingRestore();
                    bool bootRefused = KmhReadiness.State == KmhReadyState.Failed && KmhReadiness.Reason.Contains("was not applied") && !File.Exists(marker);
                    KmhReadiness.ResetForTest(was);
                    // Accepted: t:1 and whatever the live journal holds now; t:3 then appears unsettled, as one begun after queuing.
                    var live = Features.Transfers.KmhRwtTransfers.UnsettledIdsIn(Persistence.KmhDataPaths.RwtTransfersFile) ?? new HashSet<string>();
                    File.WriteAllText(marker, name + "\ndrop-unsettled\naccepted:" + string.Join(",", live.Append("t:1")));
                    File.WriteAllText(journal, "{\"next\":4,\"transfers\":[{\"id\":\"t:1\",\"kind\":\"gift\",\"state\":\"relayed\"},{\"id\":\"t:3\",\"kind\":\"gift\",\"state\":\"relayed\"}]}");
                    Persistence.KmhDataRestore.ApplyPendingRestore();
                    bool lateRefused = KmhReadiness.State == KmhReadyState.Failed && KmhReadiness.Reason.Contains("1 gift(s), trade(s) or market payment(s) began after it was queued") && !File.Exists(marker);
                    HashSet<string> S(params string[] ids) => new HashSet<string>(ids, StringComparer.Ordinal);
                    string R(HashSet<string> risk, bool drop, HashSet<string> acc) => Persistence.KmhDataRestore.Refusal(risk, drop, acc);
                    bool rules = R(S(), false, null) == null && R(S("a"), false, null) != null && R(null, false, null) != null
                                 && R(S("a", "b"), true, null) == null && R(S("a"), true, S("a", "b")) == null && R(S("a", "c"), true, S("a")) != null
                                 && R(null, true, S("*")) == null && R(S("z"), true, S("*")) == null && R(null, true, S("a")) != null;
                    bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Persistence.KmhDataRestore", "ApplyPendingRestore").Contains("Refusal");
                    File.WriteAllText(journal, "{");
                    int unreadable = Persistence.KmhDataRestore.TransfersAtRisk(backup, none);
                    bool ok = empty == 0 && owedThen == 1 && stillOwed == 1 && bothSides == 2 && unreadable == -1 && refused && told && bootRefused && lateRefused && rules && wired;
                    return (ok, $"empty {empty}, owed then {owedThen}, still owed {stillOwed}, both sides {bothSides}, unreadable {unreadable}; queue refused {refused}, told with what it accepted {told}; boot refused {bootRefused}, one begun after queuing refused {lateRefused}, rules {rules}, wired {wired}");
                }
                finally
                {
                    KmhReadiness.ResetForTest(was);
                    try { if (had == null) File.Delete(marker); else File.WriteAllText(marker, had); } catch (Exception) { }
                    try { Directory.Delete(backup, true); } catch (Exception) { }
                }
            });

            Check("Transfers: a current client's gift waits for that session's next save; a session that ends or a server that stops before that save delivers nothing, and after it delivers anyway; a receiver gone by the save sends it back", () =>
            {
                var J = typeof(Features.Transfers.KmhRwtTransfers);
                var sent = new List<(string to, int step)>();
                int ids = 900000 + new Random().Next(1000) * 10;
                ServerClient Fake(string name)
                {
                    var c = new ServerClient(null, null, createListener: false);
                    c.GetData<UserFile>(new UserFile { Username = name });
                    HarmonyLib.AccessTools.Property(typeof(ServerClient), "ID").SetValue(c, ids++);
                    return c;
                }
                string an = "selftest_hold_a_" + Guid.NewGuid().ToString("N").Substring(0, 6), bn = "selftest_hold_b_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                ServerClient a = Fake(an), a2 = Fake(an), b = Fake(bn), a3 = Fake(an), a4 = Fake(an);
                string saveAfter = Path.Combine(Path.GetTempPath(), "kmh-selftest-save-" + Guid.NewGuid().ToString("N") + ".json"), saveBefore = saveAfter + ".old";
                Features.Transfers.KmhRwtTransfers.ResetForTest();
                bool hooked0 = Patch_PM_Saves_ServerCopy.Hooked, trades0 = Features.FeaturesConfig.Current.RwtDirectTrades;
                var kmh = new List<(string kind, object data)>();
                object Field(object data, string name) => data?.GetType().GetProperty(name)?.GetValue(data);
                bool Announced(string id) => kmh.Any(k => k.kind == SubProtocol.KmhProtocol.Kind.RwtTransferAnnounce && Field(k.data, "i") as string == id && Field(k.data, "n") == null);
                bool NotComing(string id) => kmh.Any(k => k.kind == SubProtocol.KmhProtocol.Kind.RwtTransferAnnounce && Field(k.data, "i") as string == id && Field(k.data, "n") is true);
                bool Noticed(string text) => kmh.Any(k => k.kind == SubProtocol.KmhProtocol.Kind.Notice && Field(k.data, "text") as string == text);
                try
                {
                    SubProtocol.KmhRouter.OutboundForTest = (c, kind, data) => kmh.Add((kind, data));
                    typeof(Patch_PM_Transfers_Journal).GetMethod("Prepare", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
                    // The runner applies no patches: hook the save step as boot does, so a returned trade is tried against the real RWT method.
                    ((IEnumerable<HarmonyLib.CodeInstruction>)typeof(Patch_PM_Saves_ServerCopy).GetMethod("Transpiler", BindingFlags.NonPublic | BindingFlags.Static)
                        .Invoke(null, new object[] { HarmonyLib.PatchProcessor.GetOriginalInstructions(Patch_PM_Saves_ServerCopy.Target()) })).ToList();
                    SubProtocol.KmhHandshakeHandler.StoreClientCaps(a, new[] { SubProtocol.KmhClientCapabilities.RwtTransfers, SubProtocol.KmhClientCapabilities.TradeDelivery });
                    foreach (ServerClient c in new[] { a, b }) Network.ServerClients.TryAdd(c, -1);
                    Patch_PM_Transfers_Journal.SentForTest = (to, step) => sent.Add((to.GetData<UserFile>()?.Username, step));
                    byte[] payload = Patch_PM_Transfers_Journal.PacketBytesForTest(Features.Transfers.KmhRwtTransfers.Gift, Features.Transfers.KmhRwtTransfers.Request, new List<string> { "selftest-thing" });
                    int sa = Patch_ServerNetwork_SkipUnloggedPeers.SessionId(a);
                    string W = Features.Transfers.KmhRwtTransfers.AwaitingSave;
                    var r1 = Features.Transfers.KmhRwtTransfers.Open("gift", an, bn, "h1", 1, 0, payload, W, sa);
                    Patch_PM_Transfers_Journal.OnSenderSaved(a2);
                    bool otherSession = Features.Transfers.KmhRwtTransfers.Count(x => x.Id == r1.Id && x.State == W) == 1 && sent.Count == 0;
                    Patch_PM_Transfers_Journal.OnSenderSaved(a);
                    bool released = Features.Transfers.KmhRwtTransfers.Count(x => x.Id == r1.Id && x.State == Features.Transfers.KmhRwtTransfers.Relayed && x.To == bn) == 1
                                    && sent.Count == 1 && sent[0] == (bn, Features.Transfers.KmhRwtTransfers.Request);
                    var r2 = Features.Transfers.KmhRwtTransfers.Open("gift", an, bn, "h2", 1, 0, payload, W, sa);
                    Patch_PM_Transfers_Journal.OnSessionEnd(a);
                    bool dropped = Features.Transfers.KmhRwtTransfers.Snapshot().Any(x => x.Id == r2.Id && x.State == Features.Transfers.KmhRwtTransfers.SenderUnsaved && x.Payload == null) && sent.Count == 1
                                   && Features.Transfers.KmhRwtTransfers.TakeServerCopy(an) && !Features.Transfers.KmhRwtTransfers.ForcesServerCopy(an);
                    File.WriteAllText(saveAfter, "after"); File.WriteAllText(saveBefore, "before");
                    var r5 = Features.Transfers.KmhRwtTransfers.Open("gift", an, bn, "h5", 1, 0, payload, W, sa, saveAfter);
                    var r6 = Features.Transfers.KmhRwtTransfers.Open("gift", an, bn, "h6", 1, 0, payload, W, sa, saveBefore);
                    File.SetLastWriteTimeUtc(saveAfter, DateTime.UtcNow.AddSeconds(5)); File.SetLastWriteTimeUtc(saveBefore, DateTime.UtcNow.AddMinutes(-5));
                    Patch_PM_Transfers_Journal.OnSessionEnd(a);
                    bool savedThenLeft = Features.Transfers.KmhRwtTransfers.Count(x => x.Id == r5.Id && x.State == Features.Transfers.KmhRwtTransfers.Relayed && x.To == bn) == 1
                                         && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == r6.Id && x.State == Features.Transfers.KmhRwtTransfers.SenderUnsaved) == 1
                                         && sent.Count == 2 && sent[1] == (bn, Features.Transfers.KmhRwtTransfers.Request);
                    Network.ServerClients.TryRemove(b, out _);
                    var r3 = Features.Transfers.KmhRwtTransfers.Open("gift", an, bn, "h3", 1, 0, payload, W, sa);
                    Patch_PM_Transfers_Journal.OnSenderSaved(a);
                    // The sender's game is current, so the gift is announced to it by id first, not sent.
                    bool back = Features.Transfers.KmhRwtTransfers.Snapshot().Any(x => x.Id == r3.Id && x.State == Features.Transfers.KmhRwtTransfers.Undelivered && x.To == an && x.ToSender)
                                && sent.Count == 2 && Announced(r3.Id);
                    var r4 = Features.Transfers.KmhRwtTransfers.Open("gift", an, bn, "h4", 1, 0, payload, W, 987654);
                    var r7 = Features.Transfers.KmhRwtTransfers.Open("gift", an, bn, "h7", 1, 0, payload, W, 987654, saveAfter);
                    Features.Transfers.KmhRwtTransfers.TakeServerCopy(an);
                    var expired = Features.Transfers.KmhRwtTransfers.ExpireHeldForSave();
                    bool restart = expired == (1, 1) && Features.Transfers.KmhRwtTransfers.Snapshot().Any(x => x.Id == r4.Id && x.State == Features.Transfers.KmhRwtTransfers.SenderUnsaved)
                                   && Features.Transfers.KmhRwtTransfers.Snapshot().Any(x => x.Id == r7.Id && x.State == Features.Transfers.KmhRwtTransfers.Undelivered && x.Payload != null)
                                   && Features.Transfers.KmhRwtTransfers.TakeServerCopy(an);

                    // A login before the old session's end is noticed: that session's hold is decided by the copy about to be sent, which then loads.
                    var r8 = Features.Transfers.KmhRwtTransfers.Open("gift", an, bn, "h8", 1, 0, payload, W, sa);
                    var r9 = Features.Transfers.KmhRwtTransfers.Open("gift", an, bn, "h9", 1, 0, payload, W, Patch_ServerNetwork_SkipUnloggedPeers.SessionId(a2));
                    bool forcedNow = Patch_PM_Saves_ServerCopy.ForceFor(false, a2), forcedAgain = Patch_PM_Saves_ServerCopy.ForceFor(false, a2);
                    // Only a save from the session that was sent the copy ends it: another session's, or none at all (a failed,
                    // refused or interrupted load), leaves the next login forced again.
                    bool otherKept = !Features.Transfers.KmhRwtTransfers.ServerCopyLoaded(an, a) && Features.Transfers.KmhRwtTransfers.ForcesServerCopy(an);
                    bool loaded = Features.Transfers.KmhRwtTransfers.ServerCopyLoaded(an, a2) && !Features.Transfers.KmhRwtTransfers.ForcesServerCopy(an)
                                  && !Patch_PM_Saves_ServerCopy.ForceFor(false, a2);
                    // A reason added after the copy went out outlives that session's save.
                    Features.Transfers.KmhRwtTransfers.MarkServerCopy(an);
                    Patch_PM_Saves_ServerCopy.ForceFor(false, a2);
                    Features.Transfers.KmhRwtTransfers.MarkServerCopy(an);
                    bool newer = !Features.Transfers.KmhRwtTransfers.ServerCopyLoaded(an, a2) && Features.Transfers.KmhRwtTransfers.TakeServerCopy(an);
                    bool atLoad = forcedNow && forcedAgain && otherKept && loaded && newer && Patch_PM_Saves_ServerCopy.ForceFor(true, a2)
                                  && Features.Transfers.KmhRwtTransfers.Snapshot().Any(x => x.Id == r8.Id && x.State == Features.Transfers.KmhRwtTransfers.SenderUnsaved)
                                  && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == r9.Id && x.State == W) == 1;

                    // A stop ends every open trade: each side is owed back what it had out, and loads the server's copy next.
                    Features.Transfers.KmhRwtTransfers.TakeServerCopy(an);
                    Features.Transfers.KmhRwtTransfers.TakeServerCopy(bn);
                    var t1 = Features.Transfers.KmhRwtTransfers.Open("trade", an, bn, "t1", 1, 0, payload, Features.Transfers.KmhRwtTransfers.Asked);
                    var t2 = Features.Transfers.KmhRwtTransfers.Open("trade", bn, an, "t2", 1, 0, payload, Features.Transfers.KmhRwtTransfers.Asked);
                    Features.Transfers.KmhRwtTransfers.Move(x => x.Id == t2.Id, Features.Transfers.KmhRwtTransfers.Countered, false,
                                                            x => { x.Offer = x.Payload; x.CounterAt = DateTime.UtcNow.Ticks; x.CounterSave = saveAfter; });
                    var t3 = Features.Transfers.KmhRwtTransfers.Open("trade", an, bn, "t3", 1, 0, payload, Features.Transfers.KmhRwtTransfers.Asked, 0, saveAfter);
                    string giftHash = Patch_PM_Transfers_Journal.Hash(Patch_PM_Transfers_Journal.Decode(payload));
                    int endedTrades = Features.Transfers.KmhRwtTransfers.EndTradesFromLastRun();
                    var owedAtStart = Features.Transfers.KmhRwtTransfers.Snapshot().Where(x => x.Kind == "gift" && x.From == an && x.To == an && x.ToSender
                                                                                               && x.State == Features.Transfers.KmhRwtTransfers.Undelivered && x.Hash == giftHash && x.Payload != null).ToList();
                    bool tradesEnded = endedTrades == 3 && Features.Transfers.KmhRwtTransfers.Snapshot().Count(x => (x.Id == t1.Id || x.Id == t2.Id || x.Id == t3.Id)
                                       && x.State == Features.Transfers.KmhRwtTransfers.Abandoned && x.Payload == null && x.Offer == null) == 3
                                       && owedAtStart.Count == 2 && Features.Transfers.KmhRwtTransfers.TakeServerCopy(an) && Features.Transfers.KmhRwtTransfers.TakeServerCopy(bn);
                    foreach (var o in owedAtStart) Features.Transfers.KmhRwtTransfers.Move(x => x.Id == o.Id, Features.Transfers.KmhRwtTransfers.Placed, true);
                    string s0 = Master.SavesPath, st0 = Master.SettlementsPath;
                    string settlements = Path.Combine(Path.GetTempPath(), "kmh-selftest-settlements-" + Guid.NewGuid().ToString("N"));
                    bool path, relayed, countered, counterLeft, ownBack, claimFirst, bothHalves, paused, full, unwritten, unsavedWaits;
                    string mine;
                    try
                    {
                        Master.SavesPath = Path.GetTempPath();
                        a.GetData<UserFile>().Hash = "selftesthash";
                        bool byName = Patch_PM_Transfers_Journal.SaveKey == "get_Username";
                        mine = Path.Combine(Path.GetTempPath(), (byName ? an : "selftesthash") + KmhSplitSaves.Ext);
                        path = Patch_PM_Transfers_Journal.SavePath(a) == mine && (byName || Patch_PM_Transfers_Journal.SavePath(b) == null);
                        Network.ServerClients.TryAdd(b, -1);
                        Directory.CreateDirectory(settlements);
                        Master.SettlementsPath = settlements;
                        object home = Activator.CreateInstance(RwtFile("FL_Settlement"));
                        HarmonyLib.Traverse.Create(home).Property("Tile").SetValue(4242);
                        HarmonyLib.Traverse.Create(home).Property("Username").SetValue(bn);
                        File.WriteAllText(Path.Combine(settlements, "4242.json"), Newtonsoft.Json.JsonConvert.SerializeObject(home));
                        object gift = Patch_PM_Transfers_Journal.Decode(payload);
                        HarmonyLib.AccessTools.Property(gift.GetType(), "ToTile").SetValue(gift, 4242);
                        typeof(Patch_PM_Transfers_Journal).GetMethod("Relay", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { a, gift, payload });
                        relayed = Features.Transfers.KmhRwtTransfers.Snapshot().Any(x => x.State == W && x.From == an && x.To == bn && x.SenderSave == mine)
                                  && sent.Last() == (an, Features.Transfers.KmhRwtTransfers.Accept);

                        // A counter-offer keeps the original offer; if the one who countered leaves, the sender gets that offer back.
                        object homeA = Activator.CreateInstance(RwtFile("FL_Settlement"));
                        HarmonyLib.Traverse.Create(homeA).Property("Tile").SetValue(4343);
                        HarmonyLib.Traverse.Create(homeA).Property("Username").SetValue(an);
                        File.WriteAllText(Path.Combine(settlements, "4343.json"), Newtonsoft.Json.JsonConvert.SerializeObject(homeA));
                        byte[] offer = Patch_PM_Transfers_Journal.PacketBytesForTest(Features.Transfers.KmhRwtTransfers.Trade, Features.Transfers.KmhRwtTransfers.Request, new List<string> { "selftest-offer" });
                        byte[] counterBytes = Patch_PM_Transfers_Journal.PacketBytesForTest(Features.Transfers.KmhRwtTransfers.Trade, Features.Transfers.KmhRwtTransfers.ReRequest, new List<string> { "selftest-counter" });
                        var tr = Features.Transfers.KmhRwtTransfers.Open("trade", an, bn, Patch_PM_Transfers_Journal.Hash(Patch_PM_Transfers_Journal.Decode(offer)), 1, 0, offer, Features.Transfers.KmhRwtTransfers.Asked);
                        object counterPacket = Patch_PM_Transfers_Journal.Decode(counterBytes);
                        HarmonyLib.AccessTools.Property(counterPacket.GetType(), "ToTile").SetValue(counterPacket, 4343);
                        typeof(Patch_PM_Transfers_Journal).GetMethod("Answer", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { b, counterPacket, counterBytes });
                        countered = Features.Transfers.KmhRwtTransfers.Snapshot().Any(x => x.Id == tr.Id && x.State == Features.Transfers.KmhRwtTransfers.Countered
                                    && x.Offer == Convert.ToBase64String(offer) && x.Payload == Convert.ToBase64String(counterBytes))
                                    && sent.Last() == (an, Features.Transfers.KmhRwtTransfers.ReRequest);
                        // A second counter finds no open request to claim: it goes back to its sender, never on to the offerer.
                        int sentC = sent.Count;
                        typeof(Patch_PM_Transfers_Journal).GetMethod("Answer", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { b, counterPacket, counterBytes });
                        countered = countered && sent.Count == sentC + 1 && sent.Last() == (bn, Features.Transfers.KmhRwtTransfers.ReReject)
                                    && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == tr.Id && x.State == Features.Transfers.KmhRwtTransfers.Countered) == 1;
                        Features.Transfers.KmhRwtTransfers.TakeServerCopy(bn);
                        Features.Transfers.KmhRwtTransfers.OnSaved(an, a);
                        Patch_PM_Transfers_Journal.OnSessionEnd(b);
                        // The offer stays owed to the offerer until their game confirms the answer after a save.
                        counterLeft = Features.Transfers.KmhRwtTransfers.Snapshot().Any(x => x.Id == tr.Id && x.State == Features.Transfers.KmhRwtTransfers.Settling && x.SettleTo == an
                                          && x.SettleOwn && x.SettleFinal == Features.Transfers.KmhRwtTransfers.BackToSender && x.SettleHash == tr.Hash
                                          && x.Payload == Convert.ToBase64String(offer) && x.Offer == null)
                                      && sent.Last() == (an, Features.Transfers.KmhRwtTransfers.Reject)
                                      && Features.Transfers.KmhRwtTransfers.TakeServerCopy(bn) && !Features.Transfers.KmhRwtTransfers.Snapshot().Any(x => x.To == bn && x.ToSender);
                        Features.Transfers.KmhRwtTransfers.OnAck(b, SubProtocol.KmhEnvelope.ParseForTest(new { h = tr.Hash, o = "traded" }), true);
                        bool otherAck = Features.Transfers.KmhRwtTransfers.Count(x => x.Id == tr.Id && x.State == Features.Transfers.KmhRwtTransfers.Settling && x.AckAs == null) == 1;
                        // A save that landed before the answer went out does not back it: the confirmation waits for the next one.
                        Features.Transfers.KmhRwtTransfers.OnAck(a, SubProtocol.KmhEnvelope.ParseForTest(new { h = tr.Hash, o = "traded" }), true);
                        bool tradeWaits = Features.Transfers.KmhRwtTransfers.Count(x => x.Id == tr.Id && x.State == Features.Transfers.KmhRwtTransfers.Settling
                                                                                     && x.AckAs == Features.Transfers.KmhRwtTransfers.BackToSender && x.Payload != null) == 1;
                        Features.Transfers.KmhRwtTransfers.OnSaved(an, a);
                        counterLeft = counterLeft && otherAck && tradeWaits
                                      && Features.Transfers.KmhRwtTransfers.Snapshot().Any(x => x.Id == tr.Id && x.State == Features.Transfers.KmhRwtTransfers.BackToSender && x.Payload == null);

                        // Only an answer that claims the open counter-offer is forwarded; once forwarded, an answer its player never
                        // confirmed is owed to them as a gift, and their next load is the server's copy.
                        byte[] reAccept = Patch_PM_Transfers_Journal.PacketBytesForTest(Features.Transfers.KmhRwtTransfers.Trade, Features.Transfers.KmhRwtTransfers.ReAccept, new List<string> { "selftest-counter" });
                        byte[] strayAccept = Patch_PM_Transfers_Journal.PacketBytesForTest(Features.Transfers.KmhRwtTransfers.Trade, Features.Transfers.KmhRwtTransfers.ReAccept, new List<string> { "selftest-other" });
                        object Toward(byte[] bytes) { object x = Patch_PM_Transfers_Journal.Decode(bytes); HarmonyLib.AccessTools.Property(x.GetType(), "FromTile").SetValue(x, 4242); return x; }
                        var tc = Features.Transfers.KmhRwtTransfers.Open("trade", an, bn, tr.Hash, 1, 0, offer, Features.Transfers.KmhRwtTransfers.Asked);
                        string counterHash = Patch_PM_Transfers_Journal.Hash(Patch_PM_Transfers_Journal.Decode(counterBytes));
                        Features.Transfers.KmhRwtTransfers.Move(x => x.Id == tc.Id, Features.Transfers.KmhRwtTransfers.Countered, false,
                            x => { x.Offer = x.Payload; x.Payload = Convert.ToBase64String(counterBytes); x.CounterHash = counterHash; });
                        MethodInfo answer = typeof(Patch_PM_Transfers_Journal).GetMethod("Answer", BindingFlags.NonPublic | BindingFlags.Static);
                        SubProtocol.KmhHandshakeHandler.StoreClientCaps(b, new[] { SubProtocol.KmhClientCapabilities.RwtTransfers });
                        int sent0 = sent.Count;
                        answer.Invoke(null, new object[] { a, Toward(strayAccept), strayAccept });
                        bool strayHeld = sent.Count == sent0 && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == tc.Id && x.State == Features.Transfers.KmhRwtTransfers.Countered) == 1;
                        answer.Invoke(null, new object[] { a, Toward(reAccept), reAccept });
                        answer.Invoke(null, new object[] { a, Toward(reAccept), reAccept });
                        // The accepter's half comes from the same claim, once; the stray and the repeated answer owe nobody anything.
                        var halves = Features.Transfers.KmhRwtTransfers.Snapshot().Where(x => x.Kind == "gift" && x.To == an && x.ToSender && x.Hash == counterHash && x.Payload != null).ToList();
                        bothHalves = halves.Count == 1 && halves[0].State == Features.Transfers.KmhRwtTransfers.Undelivered
                                     && kmh.Any(k => k.kind == SubProtocol.KmhProtocol.Kind.RwtTransferAnnounce && Field(k.data, "i") as string == halves[0].Id);
                        foreach (var half in halves) Features.Transfers.KmhRwtTransfers.Move(x => x.Id == half.Id, Features.Transfers.KmhRwtTransfers.Placed, true);
                        bool claimedOnce = sent.Count == sent0 + 1 && sent.Last() == (bn, Features.Transfers.KmhRwtTransfers.ReAccept)
                                           && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == tc.Id && x.State == Features.Transfers.KmhRwtTransfers.Settling && x.SettleTo == bn
                                                                                       && !x.SettleOwn && x.Payload == Convert.ToBase64String(offer)) == 1;
                        // An answer read before another claimed the trade loses the claim and sends nothing.
                        typeof(Patch_PM_Transfers_Journal).GetMethod("Answered", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] {
                            tc, Features.Transfers.KmhRwtTransfers.Countered, bn, Toward(reAccept), Features.Transfers.KmhRwtTransfers.ReAccept,
                            Features.Transfers.KmhRwtTransfers.Completed, false, Convert.ToBase64String(offer), null, 0L, null, null });
                        claimedOnce = claimedOnce && sent.Count == sent0 + 1
                                      && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == tc.Id && x.State == Features.Transfers.KmhRwtTransfers.Settling) == 1;
                        Patch_PM_Transfers_Journal.OnSessionEnd(b);
                        claimFirst = strayHeld && claimedOnce
                                     && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == tc.Id && x.State == Features.Transfers.KmhRwtTransfers.Completed && x.Payload == null) == 1
                                     && Features.Transfers.KmhRwtTransfers.Count(x => x.Kind == "gift" && x.To == bn && x.From == bn && x.ToSender && x.Hash == tr.Hash
                                                                                 && x.State == Features.Transfers.KmhRwtTransfers.Undelivered && x.Payload != null) == 1
                                     && Features.Transfers.KmhRwtTransfers.TakeServerCopy(bn);
                        // A game that cannot confirm is given RWT's answer and the trade closed, never owed it a second time.
                        SubProtocol.KmhHandshakeHandler.StoreClientCaps(b, new string[0]);
                        var tc2 = Features.Transfers.KmhRwtTransfers.Open("trade", an, bn, tr.Hash, 1, 0, offer, Features.Transfers.KmhRwtTransfers.Asked);
                        Features.Transfers.KmhRwtTransfers.Move(x => x.Id == tc2.Id, Features.Transfers.KmhRwtTransfers.Countered, false,
                            x => { x.Offer = x.Payload; x.Payload = Convert.ToBase64String(counterBytes); x.CounterHash = counterHash; });
                        answer.Invoke(null, new object[] { a, Toward(reAccept), reAccept });
                        Patch_PM_Transfers_Journal.OnSessionEnd(b);
                        claimFirst = claimFirst && sent.Last() == (bn, Features.Transfers.KmhRwtTransfers.ReAccept)
                                     && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == tc2.Id && x.State == Features.Transfers.KmhRwtTransfers.Completed && x.Payload == null) == 1
                                     && Features.Transfers.KmhRwtTransfers.Count(x => x.Kind == "gift" && x.To == bn && x.ToSender && x.State == Features.Transfers.KmhRwtTransfers.Undelivered) == 1
                                     && !Features.Transfers.KmhRwtTransfers.ForcesServerCopy(bn);

                        // A sender who leaves with an offer out after their last save is owed it back as a gift to their own colony.
                        object offerTiles = Patch_PM_Transfers_Journal.Decode(offer);
                        HarmonyLib.AccessTools.Property(offerTiles.GetType(), "FromTile").SetValue(offerTiles, 4343);
                        HarmonyLib.AccessTools.Property(offerTiles.GetType(), "ToTile").SetValue(offerTiles, 4242);
                        byte[] offerOut = Patch_PM_Transfers_Journal.Encode(offerTiles);
                        File.SetLastWriteTimeUtc(saveAfter, DateTime.UtcNow.AddMinutes(5));
                        var ta = Features.Transfers.KmhRwtTransfers.Open("trade", an, bn, Patch_PM_Transfers_Journal.Hash(offerTiles), 1, 0, offerOut, Features.Transfers.KmhRwtTransfers.Asked, 0, saveAfter);
                        Features.Transfers.KmhRwtTransfers.TakeServerCopy(an);
                        Patch_PM_Transfers_Journal.OnSessionEnd(a);
                        var own =Features.Transfers.KmhRwtTransfers.Snapshot().FirstOrDefault(x => x.Kind == "gift" && x.From == an && x.To == an && x.ToSender
                                                && x.State == Features.Transfers.KmhRwtTransfers.Undelivered && x.Hash == ta.Hash && x.Payload != null);
                        object ownPacket = own == null ? null : Patch_PM_Transfers_Journal.Decode(Convert.FromBase64String(own.Payload));
                        ownBack = Patch_PM_Saves_ServerCopy.Hooked && ownPacket != null
                                  && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == ta.Id && x.State == Features.Transfers.KmhRwtTransfers.Abandoned && x.Payload == null) == 1
                                  && Patch_PM_Transfers_Journal.Mode(ownPacket) == Features.Transfers.KmhRwtTransfers.Gift
                                  && Convert.ToInt32(HarmonyLib.AccessTools.Property(ownPacket.GetType(), "ToTile").GetValue(ownPacket)) == 4343
                                  && Features.Transfers.KmhRwtTransfers.TakeServerCopy(an);

                        // With direct trades off, or the journal full, a request is answered "not available" with a notice, and nothing is opened.
                        MethodInfo relay = typeof(Patch_PM_Transfers_Journal).GetMethod("Relay", BindingFlags.NonPublic | BindingFlags.Static);
                        Network.ServerClients.TryAdd(a, -1);
                        int records = Features.Transfers.KmhRwtTransfers.Count(_ => true), sent1 = sent.Count;
                        Features.FeaturesConfig.Current.RwtDirectTrades = false;
                        object tradeAsk = Patch_PM_Transfers_Journal.Decode(offer);
                        HarmonyLib.AccessTools.Property(tradeAsk.GetType(), "ToTile").SetValue(tradeAsk, 4242);
                        relay.Invoke(null, new object[] { a, tradeAsk, offer });
                        paused = sent.Count == sent1 + 1 && sent.Last() == (an, Features.Transfers.KmhRwtTransfers.Recover)
                                 && Features.Transfers.KmhRwtTransfers.Count(_ => true) == records && Noticed(Patch_PM_Transfers_Journal.TradesPaused);
                        Features.FeaturesConfig.Current.RwtDirectTrades = true;
                        // A game that places the counter-offer itself could get it after the trade was called off, so it is refused first.
                        SubProtocol.KmhHandshakeHandler.StoreClientCaps(a, new[] { SubProtocol.KmhClientCapabilities.RwtTransfers });
                        int sentOld = sent.Count;
                        relay.Invoke(null, new object[] { a, tradeAsk, offer });
                        paused = paused && sent.Count == sentOld + 1 && sent.Last() == (an, Features.Transfers.KmhRwtTransfers.Recover)
                                 && Features.Transfers.KmhRwtTransfers.Count(_ => true) == records && Noticed(Patch_PM_Transfers_Journal.TradeNeedsUpdate);
                        SubProtocol.KmhHandshakeHandler.StoreClientCaps(a, new[] { SubProtocol.KmhClientCapabilities.RwtTransfers, SubProtocol.KmhClientCapabilities.TradeDelivery });
                        relay.Invoke(null, new object[] { a, tradeAsk, offer });
                        paused = paused && Features.Transfers.KmhRwtTransfers.Count(x => x.Kind == "trade" && x.State == Features.Transfers.KmhRwtTransfers.Asked && x.From == an) == 1;
                        Features.Transfers.KmhRwtTransfers.CapForTest = Features.Transfers.KmhRwtTransfers.StoredBytes() + 4;
                        object giftAsk = Patch_PM_Transfers_Journal.Decode(payload);
                        HarmonyLib.AccessTools.Property(giftAsk.GetType(), "ToTile").SetValue(giftAsk, 4242);
                        int records2 = Features.Transfers.KmhRwtTransfers.Count(_ => true), sent2 = sent.Count;
                        relay.Invoke(null, new object[] { a, giftAsk, payload });
                        full = sent.Count == sent2 + 1 && sent.Last() == (an, Features.Transfers.KmhRwtTransfers.Recover)
                               && Features.Transfers.KmhRwtTransfers.Count(_ => true) == records2 && Noticed(Patch_PM_Transfers_Journal.JournalFull);
                        Features.Transfers.KmhRwtTransfers.CapForTest = 0;
                        // A journal that cannot be written: refused the same way, nothing kept, so nothing is accepted that a crash would lose.
                        int Notices(string text) => kmh.Count(k => k.kind == SubProtocol.KmhProtocol.Kind.Notice && Field(k.data, "text") as string == text);
                        int records3 = Features.Transfers.KmhRwtTransfers.Count(_ => true), sent3 = sent.Count, full3 = Notices(Patch_PM_Transfers_Journal.JournalFull);
                        using (Persistence.JsonFileStore.FailWritesForTest(f => f == Persistence.KmhDataPaths.RwtTransfersFile ? "selftest: disk full" : null))
                            relay.Invoke(null, new object[] { a, giftAsk, payload });
                        unwritten = sent.Count == sent3 + 1 && sent.Last() == (an, Features.Transfers.KmhRwtTransfers.Recover)
                                    && Features.Transfers.KmhRwtTransfers.Count(_ => true) == records3 && Notices(Patch_PM_Transfers_Journal.JournalFull) == full3 + 1;
                        Features.Transfers.KmhRwtTransfers.SaveToDisk();
                        // Two minutes without the sender's save deliver nothing: the hold waits for that save or the sender's leaving.
                        var wh = Features.Transfers.KmhRwtTransfers.Open("gift", an, bn, Patch_PM_Transfers_Journal.Hash(giftAsk), 1, 0, payload,
                                                                         Features.Transfers.KmhRwtTransfers.AwaitingSave);
                        int sent4 = sent.Count;
                        Patch_PM_Transfers_Journal.StillUnsaved(a, wh.Id);
                        unsavedWaits = sent.Count == sent4 &&Features.Transfers.KmhRwtTransfers.Count(x => x.Id == wh.Id && x.State == Features.Transfers.KmhRwtTransfers.AwaitingSave && x.Payload != null) == 1;
                        Features.Transfers.KmhRwtTransfers.Move(x => x.Id == wh.Id, Features.Transfers.KmhRwtTransfers.Abandoned, true);
                    }
                    finally
                    {
                        Master.SavesPath = s0; Master.SettlementsPath = st0;
                        try { Directory.Delete(settlements, true); } catch (Exception) { }
                    }
                    // Every delivery to a current game is announced by its id and sent only once that game says its save lacks that id;
                    // its confirmation closes that copy alone, so of two identical gifts neither is taken for the other.
                    MethodInfo ready = typeof(Features.Transfers.KmhRwtTransfers).GetMethod("OnReady", BindingFlags.NonPublic | BindingFlags.Static);
                    void ReadyAs(ServerClient who, object data) => ready.Invoke(null, new object[] { who, SubProtocol.KmhEnvelope.ParseForTest(data) });
                    void Ready(object data) => ReadyAs(a, data);
                    string gh = Patch_PM_Transfers_Journal.Hash(Patch_PM_Transfers_Journal.Decode(payload));
                    void Ack(ServerClient who, string id, string outcome, bool onRwt = true)
                        => Features.Transfers.KmhRwtTransfers.OnAck(who, SubProtocol.KmhEnvelope.ParseForTest(new { i = id, h = gh, o = outcome }), onRwt);
                    var og = Features.Transfers.KmhRwtTransfers.Open("gift", bn, an, gh, 1, 0, payload, Features.Transfers.KmhRwtTransfers.Undelivered);
                    var twin = Features.Transfers.KmhRwtTransfers.Open("gift", bn, an, gh, 1, 0, payload, Features.Transfers.KmhRwtTransfers.Undelivered);
                    var stale = Features.Transfers.KmhRwtTransfers.Open("gift", bn, an, "staleh", 1, 0, payload, Features.Transfers.KmhRwtTransfers.Undelivered);
                    Features.Transfers.KmhRwtTransfers.Move(x => x.Id == stale.Id, Features.Transfers.KmhRwtTransfers.Relayed, false, x => x.SentSession = 4242);
                    int before = sent.Count;
                    kmh.Clear();
                    Ready(new { });
                    bool announcedFirst = Announced(og.Id) && Announced(twin.Id) && Announced(stale.Id) && sent.Count == before
                                          && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == stale.Id && x.State == Features.Transfers.KmhRwtTransfers.Undelivered) == 1;
                    Ready(new { i = og.Id });
                    bool askedSent = sent.Count == before + 1 && sent.Last() == (an, Features.Transfers.KmhRwtTransfers.Request)
                                     && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og.Id && x.State == Features.Transfers.KmhRwtTransfers.Relayed && x.Tries == 1) == 1
                                     && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == twin.Id && x.State == Features.Transfers.KmhRwtTransfers.Undelivered) == 1;
                    Ready(new { i = og.Id });
                    Ready(new { i = "selftest:none" });
                    bool onceOnly = sent.Count == before + 1 && !NotComing(og.Id) && NotComing("selftest:none");
                    // Confirmed before any save of this session landed since it went out: kept until one does, and only this session's counts.
                    Ack(a, og.Id, "placed");
                    bool waits = Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og.Id && x.State == Features.Transfers.KmhRwtTransfers.Relayed && x.Payload != null
                                                                            && x.AckAs == Features.Transfers.KmhRwtTransfers.Placed) == 1;
                    Features.Transfers.KmhRwtTransfers.OnSaved(an, a2);
                    waits = waits && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og.Id && x.State == Features.Transfers.KmhRwtTransfers.Relayed && x.Payload != null) == 1;
                    Features.Transfers.KmhRwtTransfers.OnSaved(an, a);
                    bool byId = waits && Features.Transfers.KmhRwtTransfers.Snapshot().Any(x => x.Id == og.Id && x.State == Features.Transfers.KmhRwtTransfers.Placed && x.Payload == null)
                                && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == twin.Id && x.State == Features.Transfers.KmhRwtTransfers.Undelivered) == 1;
                    Ack(a, twin.Id, "held", onRwt: false);
                    bool held = Features.Transfers.KmhRwtTransfers.Count(x => x.Id == twin.Id && x.State == Features.Transfers.KmhRwtTransfers.Held && x.Payload != null) == 1;
                    Ready(new { i = twin.Id });
                    bool heldNotSent = sent.Count == before + 1 && NotComing(twin.Id);
                    bool reoffered = announcedFirst && askedSent && onceOnly && byId && held && heldNotSent;
                    // A save landed since the copy went out backs a confirmation at once; one left waiting when its session ends, or the
                    // server restarts, is dropped and the gift stays owed, so the next load is asked about it again.
                    var og2 = Features.Transfers.KmhRwtTransfers.Open("gift", bn, an, gh, 1, 0, payload, Features.Transfers.KmhRwtTransfers.Undelivered);
                    Ready(new { i = og2.Id });
                    Features.Transfers.KmhRwtTransfers.OnSaved(an, a);
                    Ack(a, og2.Id, "placed");
                    bool atOnce = Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og2.Id && x.State == Features.Transfers.KmhRwtTransfers.Placed && x.Payload == null) == 1;
                    var og3 = Features.Transfers.KmhRwtTransfers.Open("gift", bn, an, gh, 1, 0, payload, Features.Transfers.KmhRwtTransfers.Undelivered);
                    Ready(new { i = og3.Id });
                    Features.Transfers.KmhRwtTransfers.Move(x => x.Id == og3.Id, Features.Transfers.KmhRwtTransfers.Undelivered, false);
                    Ack(a2, og3.Id, "placed");
                    bool pended = Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og3.Id && x.AckAs == Features.Transfers.KmhRwtTransfers.Placed) == 1;
                    Patch_PM_Transfers_Journal.OnSessionEnd(a2);
                    Features.Transfers.KmhRwtTransfers.OnSaved(an, a2);
                    bool sessionGone = pended && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og3.Id && x.State == Features.Transfers.KmhRwtTransfers.Undelivered
                                                                                                  && x.AckAs == null && x.Payload != null) == 1;
                    var og4 = Features.Transfers.KmhRwtTransfers.Open("gift", bn, an, gh, 1, 0, payload, Features.Transfers.KmhRwtTransfers.Undelivered);
                    Ready(new { i = og4.Id });
                    Ack(a, og4.Id, "placed");
                    bool pended4 = Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og4.Id && x.AckAs == Features.Transfers.KmhRwtTransfers.Placed) == 1;
                    Features.Transfers.KmhRwtTransfers.LoadFromDisk();
                    bool restartGone = pended4 && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og4.Id && x.AckAs == null && x.Payload != null) == 1;
                    // Only RWT's own connection settles, behind the uploads before it: on the Colony Nexus link, or behind a newer
                    // upload that failed after an older one landed, the gift stays owed, and the next session's load recovers it.
                    foreach (ServerClient c in new[] { a3, a4 })
                    {
                        SubProtocol.KmhHandshakeHandler.StoreClientCaps(c, new[] { SubProtocol.KmhClientCapabilities.RwtTransfers });
                        Network.ServerClients.TryAdd(c, -1);
                    }
                    var og5 = Features.Transfers.KmhRwtTransfers.Open("gift", bn, an, gh, 1, 0, payload, Features.Transfers.KmhRwtTransfers.Undelivered);
                    ReadyAs(a3, new { i = og5.Id });
                    Features.Transfers.KmhRwtTransfers.OnSaved(an, a3);
                    Ack(a3, og5.Id, "placed", onRwt: false);
                    bool linkIgnored = Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og5.Id && x.State == Features.Transfers.KmhRwtTransfers.Relayed && x.AckAs == null && x.Payload != null) == 1;
                    Features.Transfers.KmhRwtTransfers.UploadStarted(a3);
                    Ack(a3, og5.Id, "placed");
                    bool newerFailed = Features.Transfers.KmhRwtTransfers.SavedAt(a3) == 0
                                       && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og5.Id && x.State == Features.Transfers.KmhRwtTransfers.Relayed
                                                                                   && x.AckAs == Features.Transfers.KmhRwtTransfers.Placed && x.Payload != null) == 1;
                    Patch_PM_Transfers_Journal.OnSessionEnd(a3);
                    int sent5 = sent.Count;
                    ReadyAs(a4, new { });
                    ReadyAs(a4, new { i = og5.Id });
                    bool redelivered = sent.Count == sent5 + 1 && sent.Last() == (an, Features.Transfers.KmhRwtTransfers.Request)
                                       && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og5.Id && x.State == Features.Transfers.KmhRwtTransfers.Relayed && x.AckAs == null && x.Tries == 2) == 1;
                    Features.Transfers.KmhRwtTransfers.UploadStarted(a4);
                    Features.Transfers.KmhRwtTransfers.OnSaved(an, a4);
                    Ack(a4, og5.Id, "placed");
                    bool recovered = Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og5.Id && x.State == Features.Transfers.KmhRwtTransfers.Placed && x.Payload == null) == 1;
                    int records5 = Features.Transfers.KmhRwtTransfers.Count(_ => true), sentDup = sent.Count;
                    Ack(a4, og5.Id, "placed");
                    Ack(a4, og5.Id, "placed", onRwt: false);
                    bool repeatQuiet = recovered && Features.Transfers.KmhRwtTransfers.Count(_ => true) == records5 && sent.Count == sentDup
                                       && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og5.Id && x.State == Features.Transfers.KmhRwtTransfers.Placed && x.Payload == null) == 1;
                    // Through the router: RWT's connection carries a confirmation even where feature traffic over its chat is off, and
                    // only there does it settle; the same envelope on the Colony Nexus link is heard and settles nothing.
                    KmhReadyState ready0 = KmhReadiness.State;
                    var enforcement = Features.Enforcement.EnforcementConfig.Current;
                    bool enforced0 = enforcement.Enabled, viaRouter;
                    var transport0 = Features.Transport.TransportConfig.ApplyForTest(new Features.Transport.TransportConfig { AllowChatTransportFallback = false });
                    try
                    {
                        enforcement.Enabled = false;
                        KmhReadiness.ResetForTest(KmhReadyState.Ready);
                        if (!SubProtocol.KmhRouter.IsRegistered(SubProtocol.KmhProtocol.Kind.RwtTransferAck)) Features.Transfers.KmhRwtTransfers.Register();
                        SubProtocol.KmhHandshakeHandler.MarkCompatible(a4);
                        Features.Enforcement.EnforcementAdmission.AdmitUnheldForTest(a4);
                        var og6 = Features.Transfers.KmhRwtTransfers.Open("gift", bn, an, gh, 1, 0, payload, Features.Transfers.KmhRwtTransfers.Undelivered);
                        ReadyAs(a4, new { i = og6.Id });
                        Features.Transfers.KmhRwtTransfers.UploadStarted(a4);
                        Features.Transfers.KmhRwtTransfers.OnSaved(an, a4);
                        string wire = new SubProtocol.KmhEnvelope(SubProtocol.KmhProtocol.Kind.RwtTransferAck, new { i = og6.Id, h = gh, o = "placed" }).Serialize();
                        SubProtocol.KmhRouter.HandleInbound(a4, SubProtocol.KmhEnvelope.TryParse(wire));
                        bool linkOpen = Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og6.Id && x.State == Features.Transfers.KmhRwtTransfers.Relayed && x.AckAs == null && x.Payload != null) == 1;
                        SubProtocol.KmhRouter.HandleInbound(a4, SubProtocol.KmhEnvelope.TryParse(wire), overChat: true);
                        viaRouter = linkOpen && !SubProtocol.KmhRouter.OnRwtConnection
                                    && Features.Transfers.KmhRwtTransfers.Count(x => x.Id == og6.Id && x.State == Features.Transfers.KmhRwtTransfers.Placed && x.Payload == null) == 1;
                    }
                    finally
                    {
                        Features.Transport.TransportConfig.ApplyForTest(transport0);
                        enforcement.Enabled = enforced0;
                        KmhReadiness.ResetForTest(ready0);
                    }
                    bool ordered = linkIgnored && newerFailed && redelivered && recovered && repeatQuiet && viaRouter;
                    bool backed = atOnce && sessionGone && restartGone && ordered;
                    bool holds = Patch_PM_Transfers_Journal.HoldsForSave(Features.Transfers.KmhRwtTransfers.Gift, a) &&Patch_PM_Transfers_Journal.HoldsForSave(Features.Transfers.KmhRwtTransfers.Pod, a)
                                 && !Patch_PM_Transfers_Journal.HoldsForSave(Features.Transfers.KmhRwtTransfers.Trade, a) && !Patch_PM_Transfers_Journal.HoldsForSave(Features.Transfers.KmhRwtTransfers.Gift, b);
                    // Where RWT's save write is not found, nothing could release a hold: the gift goes at once.
                    string key0 = Patch_PM_Transfers_Journal.SaveKey;
                    Patch_PM_Transfers_Journal._saveKey = "";
                    bool unhooked = !Patch_PM_Transfers_Journal.HoldsForSave(Features.Transfers.KmhRwtTransfers.Gift, a);
                    Patch_PM_Transfers_Journal._saveKey = key0;
                    bool ok = Patch_PM_Transfers_Journal.Applied && holds && unhooked && path && relayed && otherSession && released && dropped && savedThenLeft && back && restart
                              && atLoad && tradesEnded && countered && counterLeft && claimFirst && bothHalves && ownBack && paused && full && unwritten && unsavedWaits && reoffered && backed;
                    return (ok, $"applied {Patch_PM_Transfers_Journal.Applied}; held only for a gift from a current client {holds}, and only where saves can be seen to land {unhooked}; sender's save file named {path}, recorded by the relay {relayed}; another session's save kept it {otherSession}; own save released it {released}; two minutes unsaved deliver nothing {unsavedWaits}; ended unsaved delivered nothing and the sender loads the server's copy {dropped}; "
                              + $"ended after a save written since the hold delivered it {savedThenLeft}; receiver gone, announced back to the sender {back}; restart (unsaved, saved) {expired}, sender loads the server's copy {restart}; "
                              + $"a login decides an earlier session's hold, and the server's copy is loaded until that session saves, a newer reason outliving it {atLoad}; trades from the last run owed back to both sides {tradesEnded}; counter keeps the offer {countered}, counter-offerer left so the offer is owed back until the offerer confirms {counterLeft}; "
                              + $"answers forwarded only on a claim, unconfirmed one owed {claimFirst}; accepter handed the counter-offer once {bothHalves}; sender left after saving with an offer out, owed it back to their own colony {ownBack}; trades off refused with a notice {paused}; journal full refused with a notice {full}; journal unwritable refused with a notice, nothing kept {unwritten}; "
                              + $"deliveries announced by id, sent once when asked, confirmed by id {reoffered}; a confirmation closes only behind a save from its session landed since the copy went out "
                              + $"(at once {atOnce}, dropped when its session ends {sessionGone}, dropped at a restart {restartGone}); only on RWT's connection behind this session's latest upload, landed "
                              + $"(link ignored {linkIgnored}, an older save then a failed newer one keeps it owed {newerFailed}, offered again to the next session {redelivered}, closed behind its landed save {recovered}, repeats change nothing {repeatQuiet}, through the router only RWT's connection settles {viaRouter}); sent {string.Join(",", sent.Select(s => s.to?.Substring(0, 14) + ":" + s.step))}");
                }
                finally
                {
                    Patch_PM_Transfers_Journal.SentForTest = null;
                    SubProtocol.KmhRouter.OutboundForTest = null;
                    Features.FeaturesConfig.Current.RwtDirectTrades = trades0;
                    Patch_PM_Saves_ServerCopy.Hooked = hooked0;
                    foreach (string f in new[] { saveAfter, saveBefore }) try { File.Delete(f); } catch (Exception) { }
                    foreach (ServerClient c in new[] { a, a2, b, a3, a4 }) Network.ServerClients.TryRemove(c, out _);
                    Features.Transfers.KmhRwtTransfers.ResetForTest();
                }
            });

            Check("Market: a current client's payment or purchase settles at the first save after its mark; a session that ends first owes the payment back and returns the listing unpaid; an offline seller is paid through the ledger, never their file", () =>
            {
                Type[] hooks = { typeof(Patch_PM_Market_Payment), typeof(Patch_PM_Market_Buy), typeof(Patch_PM_Market_Payout), typeof(Patch_PM_Login_MarketPayout) };
                if (!hooks.All(t => HarmonyLib.GeneralExtensions.HasHarmonyAttribute(t))) return (false, "a market hook is not applied at boot");
                var h = new HarmonyLib.Harmony("kmh.selftest.market");
                foreach (Type t in hooks) h.CreateClassProcessor(t).Patch();
                // Harmony runs every owner's transpilers in turn, so a second copy reads the first one's output.
                var pass = (Func<IEnumerable<HarmonyLib.CodeInstruction>, IEnumerable<HarmonyLib.CodeInstruction>>)Delegate.CreateDelegate(
                    typeof(Func<IEnumerable<HarmonyLib.CodeInstruction>, IEnumerable<HarmonyLib.CodeInstruction>>), typeof(Patch_PM_Market_Payout).GetMethod("Transpiler", BindingFlags.NonPublic | BindingFlags.Static));
                _ = pass(pass(HarmonyLib.PatchProcessor.GetOriginalInstructions(Patch_PM_Market_Payout.Target())).ToList()).ToList();
                bool rerunKeeps = Patch_PM_Market_Payout.Hooked;
                _ = pass(HarmonyLib.PatchProcessor.GetOriginalInstructions(Patch_PM_Market_Payout.Target())).ToList();
                foreach (string level in new[] { "Message", "Warning", "Error" })
                {
                    MethodInfo print = HarmonyLib.AccessTools.Method(HarmonyLib.AccessTools.TypeByName("RTShared.Misc.Printer"), level);
                    if (print != null) h.Patch(print, prefix: new HarmonyLib.HarmonyMethod(typeof(KmhRwtLoginGuardSelfTest).GetMethod(nameof(SkipRwtPrint), BindingFlags.NonPublic | BindingFlags.Static)));
                }
                if (!KmhRwtMarket.Applied) { h.UnpatchAll(h.Id); return (false, $"market hooks: payment {Patch_PM_Market_Payment.Hooked}, buy {Patch_PM_Market_Buy.Hooked}, offline payout redirected {Patch_PM_Market_Payout.Redirected}, login {Patch_PM_Login_MarketPayout.Hooked}"); }
                const string W = "awaiting-save";
                var T = typeof(Features.Transfers.KmhRwtTransfers);
                int ids = 800000 + new Random().Next(1000) * 10;
                string tag = Guid.NewGuid().ToString("N").Substring(0, 6);
                string dir = Path.Combine(Path.GetTempPath(), "kmh-selftest-market-" + tag), users = Path.Combine(dir, "users"), saves = Path.Combine(dir, "saves");
                ServerClient Fake(string name, string hash, bool marks = true)
                {
                    var c = new ServerClient(null, null, createListener: false);
                    c.GetData<UserFile>(new UserFile { Username = name, Hash = hash });
                    HarmonyLib.AccessTools.Property(typeof(ServerClient), "ID").SetValue(c, ids++);
                    if (marks) SubProtocol.KmhHandshakeHandler.StoreClientCaps(c, new[] { SubProtocol.KmhClientCapabilities.RwtMarket });
                    return c;
                }
                SubProtocol.KmhEnvelope Mark(object data) => SubProtocol.KmhEnvelope.TryParse(new SubProtocol.KmhEnvelope(SubProtocol.KmhProtocol.Kind.RwtMarketPlacing, data).Serialize());
                string pn = "selftest_mkt_p_" + tag, bn = "selftest_mkt_b_" + tag, ph = "hp" + tag, sh = "hs" + tag;
                ServerClient p = Fake(pn, ph), buyer = Fake(bn, "hb" + tag);
                Type entryType = Patch_PM_Market_Payout.EntryType, marketType = HarmonyLib.AccessTools.Property(typeof(Master), "MarketFile")?.PropertyType;
                if (entryType == null || marketType == null) return (false, "RWT's market types were not found");
                object Entry(string id, int cost)
                {
                    object e = Activator.CreateInstance(entryType);
                    HarmonyLib.Traverse.Create(e).Property("Identifier").SetValue(id);
                    // RWT before 26.11 names the seller, later ones hash them.
                    if (HarmonyLib.AccessTools.Property(entryType, "OwnerHash") is PropertyInfo byHash) byHash.SetValue(e, sh);
                    else HarmonyLib.AccessTools.Property(entryType, "Owner")?.SetValue(e, "selftest_mkt_s_" + tag);
                    HarmonyLib.Traverse.Create(e).Property("ThingCost").SetValue(cost);
                    return e;
                }
                int Owed(string hash) => Features.Transfers.KmhRwtTransfers.Snapshot().Where(x => x.Kind == "market-owed" && x.Hash == hash && x.State == "owed").Sum(x => x.Silver);
                string u0 = Master.UsersPath, s0 = Master.SavesPath;
                object m0 = HarmonyLib.AccessTools.Property(typeof(Master), "MarketFile").GetValue(null);
                PropertyInfo actions = HarmonyLib.AccessTools.Property(typeof(Master), "ActionConfigs"), marketPath = HarmonyLib.AccessTools.Property(marketType, "SavePath");
                object mp0 = marketPath?.GetValue(null);
                object a0 = actions?.GetValue(null);
                Features.Transfers.KmhRwtTransfers.ResetForTest();
                try
                {
                    // RWT's boot loads its action config; the runner never boots, so RWT's defaults stand in.
                    if (actions != null && a0 == null)
                    {
                        object ac = Activator.CreateInstance(actions.PropertyType);
                        var marketAction = HarmonyLib.Traverse.Create(ac).Property("MarketAction");
                        if (marketAction.GetValue() == null) marketAction.SetValue(Activator.CreateInstance(marketAction.GetValueType()));
                        actions.SetValue(null, ac);
                    }
                    Directory.CreateDirectory(users); Directory.CreateDirectory(saves);
                    Master.UsersPath = users; Master.SavesPath = saves;
                    File.WriteAllText(Path.Combine(users, sh + ".json"), Newtonsoft.Json.JsonConvert.SerializeObject(new UserFile { Username = "selftest_mkt_s_" + tag, Hash = sh, PendingMarketPayment = 7 }));
                    object market = Activator.CreateInstance(marketType);
                    bool perListing = HarmonyLib.AccessTools.Property(entryType, "OwnerHash") != null;
                    string listings = Path.Combine(dir, "market");
                    if (perListing) Directory.CreateDirectory(listings);
                    marketPath?.SetValue(null, listings);
                    HarmonyLib.AccessTools.Property(marketType, "Entries")?.SetValue(market, Activator.CreateInstance(typeof(List<>).MakeGenericType(entryType)));
                    HarmonyLib.AccessTools.Property(typeof(Master), "MarketFile").SetValue(null, market);

                    // The live save and disconnect hooks, so the gift journal sees each market record first, as it does live.
                    MethodInfo savedHook = typeof(Patch_PM_Saves_ReceiveSave).GetMethod("Postfix", BindingFlags.NonPublic | BindingFlags.Static);
                    MethodInfo endHook = typeof(Patch_KmhSessionTeardown).GetMethod("Postfix", BindingFlags.NonPublic | BindingFlags.Static);
                    void Saved(ServerClient c) => savedHook.Invoke(null, new object[] { c, new object[] { c } });
                    void Ended(ServerClient c) => endHook.Invoke(null, new object[] { c });
                    typeof(Patch_PM_Transfers_Journal).GetMethod("Prepare", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
                    bool holds = KmhRwtMarket.Holds(p) && !KmhRwtMarket.Holds(Fake("selftest_mkt_x_" + tag, "hx" + tag, marks: false));
                    KmhRwtMarket.OpenPayment(p, 500);
                    // Through the router, from a session that never finished the Colony Nexus handshake: no gate may drop the mark.
                    SubProtocol.KmhRouter.HandleInbound(p, Mark(new { k = "pay" }), overChat: true);
                    Saved(p);
                    bool paySettled = Features.Transfers.KmhRwtTransfers.Count(x => x.Kind == "market-pay" && x.To == pn && x.State == "completed") == 1 && Owed(ph) == 0;

                    KmhRwtMarket.OpenPayment(p, 300);
                    Saved(p);
                    Ended(p);
                    bool payBack = Owed(ph) == 300 && Features.Transfers.KmhRwtTransfers.Count(x => x.Kind == "market-pay" && x.State == "restored" && x.Silver == 300) == 1;

                    KmhRwtMarket.OpenPayment(p, 200);
                    KmhRwtMarket.OnPlacing(p, Mark(new { k = "pay" }));
                    string mySave = Patch_PM_Transfers_Journal.SavePath(p);
                    File.WriteAllText(mySave, "save"); File.SetLastWriteTimeUtc(mySave, DateTime.UtcNow.AddSeconds(5));
                    Ended(p);
                    bool savedThenLeft = Owed(ph) == 300 && Features.Transfers.KmhRwtTransfers.Count(x => x.Kind == "market-pay" && x.Silver == 200 && x.State == "completed") == 1;

                    // Through the login hook, which RWT also runs for a login still held for sign-in: that one collects nothing.
                    ServerClient back = Fake(pn, ph);
                    MethodInfo atLogin = typeof(Patch_PM_Login_MarketPayout).GetMethod("Postfix", BindingFlags.NonPublic | BindingFlags.Static);
                    atLogin.Invoke(null, new object[] { back });
                    bool heldKept = KmhRwtMarket.Pending(back.GetData<UserFile>()) == 0 && Owed(ph) == 300;
                    Features.Enforcement.EnforcementAdmission.AdmitUnheldForTest(back);
                    atLogin.Invoke(null, new object[] { back });
                    bool collected = heldKept && KmhRwtMarket.Pending(back.GetData<UserFile>()) == 300 && Owed(ph) == 0;

                    object mult = HarmonyLib.Traverse.Create(RwtPackets.Action("MarketAction")).Property("PriceMultiplier").GetValue();
                    int expect = (int)(1000 / (1 + Convert.ToSingle(mult) * 2));
                    Patch_PM_Market_Payout.Pay(Entry("L1" + tag, 1000));
                    int fileAfter = KmhRwtMarket.Pending(Newtonsoft.Json.JsonConvert.DeserializeObject<UserFile>(File.ReadAllText(Path.Combine(users, sh + ".json"))));
                    bool ledger = Owed(sh) == expect && expect > 0 && fileAfter == 7;

                    KmhRwtMarket.Buyer = buyer;
                    try { Patch_PM_Market_Payout.Pay(Entry("L2" + tag, 1000)); } finally { KmhRwtMarket.Buyer = null; }
                    bool deferred = Owed(sh) == expect && Features.Transfers.KmhRwtTransfers.Count(x => x.Kind == "market-sale" && x.Hash == "L2" + tag && x.State == W) == 1;
                    KmhRwtMarket.OnPlacing(buyer, Mark(new { k = "buy", id = "L2" + tag }));
                    Saved(buyer);
                    bool sold = Owed(sh) == 2 * expect && Features.Transfers.KmhRwtTransfers.Count(x => x.Kind == "market-sale" && x.Hash == "L2" + tag && x.State == "completed") == 1;

                    KmhRwtMarket.Buyer = buyer;
                    try { Patch_PM_Market_Payout.Pay(Entry("L5" + tag, 1000)); } finally { KmhRwtMarket.Buyer = null; }
                    Saved(buyer);
                    bool unmarkedKept = Features.Transfers.KmhRwtTransfers.Count(x => x.Kind == "market-sale" && x.Hash == "L5" + tag && x.State == W) == 1;

                    KmhRwtMarket.Buyer = buyer;
                    try { Patch_PM_Market_Payout.Pay(Entry("L3" + tag, 1000)); } finally { KmhRwtMarket.Buyer = null; }
                    Ended(buyer);
                    var listed = (HarmonyLib.Traverse.Create(market).Property("Entries").GetValue() as System.Collections.IEnumerable)?.Cast<object>()
                                 .Select(e => HarmonyLib.Traverse.Create(e).Property("Identifier").GetValue() as string).ToList() ?? new List<string>();
                    bool relisted = listed.Contains("L3" + tag) && listed.Contains("L5" + tag) && Owed(sh) == 2 * expect && (!perListing || File.Exists(Path.Combine(listings, "L3" + tag + ".json")));

                    KmhRwtMarket.Buyer = buyer;
                    try { Patch_PM_Market_Payout.Pay(Entry("L4" + tag, 1000)); } finally { KmhRwtMarket.Buyer = null; }
                    marketPath?.SetValue(null, Path.Combine(dir, "missing", "market"));
                    Ended(buyer);
                    marketPath?.SetValue(null, listings);
                    bool inMemory = Patch_PM_Market_Lock.Entries().Any(e => HarmonyLib.Traverse.Create(e).Property("Identifier").GetValue() as string == "L4" + tag);
                    bool keptOpen = !inMemory && Features.Transfers.KmhRwtTransfers.Count(x => x.Kind == "market-sale" && x.Hash == "L4" + tag && x.State == W) == 1;

                    // Undone by the server's copy, so that copy is what the payer and the buyer load next, until a save from it arrives; RWT's own setting still wins.
                    bool forcedOnce = Features.Transfers.KmhRwtTransfers.ForcesServerCopy(pn) && Features.Transfers.KmhRwtTransfers.ForcesServerCopy(bn)
                                      && Patch_PM_Saves_ServerCopy.ForceFor(false, back) && Patch_PM_Saves_ServerCopy.ForceFor(false, back)
                                      && Features.Transfers.KmhRwtTransfers.ServerCopyLoaded(pn, back) && !Patch_PM_Saves_ServerCopy.ForceFor(false, back) && Patch_PM_Saves_ServerCopy.ForceFor(true, back);
                    string qn = "selftest_mkt_q_" + tag, qh = "hq" + tag;
                    ServerClient q = Fake(qn, qh), q2 = Fake(qn, qh);
                    KmhRwtMarket.OpenPayment(q, 150);
                    bool atLoad = Patch_PM_Saves_ServerCopy.ForceFor(false, q2) && Owed(qh) == 150
                                  && Features.Transfers.KmhRwtTransfers.Count(x => x.Kind == "market-pay" && x.To == qn && x.State == "restored") == 1;
                    Ended(q);
                    atLoad &= Owed(qh) == 150;
                    var savePass = (Func<IEnumerable<HarmonyLib.CodeInstruction>, IEnumerable<HarmonyLib.CodeInstruction>>)Delegate.CreateDelegate(
                        typeof(Func<IEnumerable<HarmonyLib.CodeInstruction>, IEnumerable<HarmonyLib.CodeInstruction>>), typeof(Patch_PM_Saves_ServerCopy).GetMethod("Transpiler", BindingFlags.NonPublic | BindingFlags.Static));
                    var sendSave = savePass(savePass(HarmonyLib.PatchProcessor.GetOriginalInstructions(Patch_PM_Saves_ServerCopy.Target())).ToList()).ToList();
                    int setForce = sendSave.FindIndex(ci => ci.operand is MethodInfo mi && mi.Name == "set_ForceUseSave");
                    bool loadsServerCopy = Patch_PM_Saves_ServerCopy.Hooked && setForce > 1 && sendSave.Count(ci => ci.operand as MethodInfo == Patch_PM_Saves_ServerCopy.Force) == 1
                                           && sendSave[setForce - 1].operand as MethodInfo == Patch_PM_Saves_ServerCopy.Force && sendSave[setForce - 2].opcode == System.Reflection.Emit.OpCodes.Ldarg_0;

                    var namePass =(Func<IEnumerable<HarmonyLib.CodeInstruction>, IEnumerable<HarmonyLib.CodeInstruction>>)Delegate.CreateDelegate(
                        typeof(Func<IEnumerable<HarmonyLib.CodeInstruction>, IEnumerable<HarmonyLib.CodeInstruction>>), typeof(Patch_PM_Market_UniqueId).GetMethod("Transpiler", BindingFlags.NonPublic | BindingFlags.Static));
                    MethodInfo unique = typeof(Patch_PM_Market_UniqueId).GetMethod(nameof(Patch_PM_Market_UniqueId.UniqueId), BindingFlags.NonPublic | BindingFlags.Static);
                    var onAdd = namePass(namePass(HarmonyLib.PatchProcessor.GetOriginalInstructions(Patch_PM_Market_UniqueId.Target())).ToList()).ToList();
                    bool named = Patch_PM_Market_UniqueId.Hooked && onAdd.Count(ci => ci.operand as MethodInfo == unique) == 1;
                    string stamp = "1700000000000", taken = Patch_PM_Market_UniqueId.Hash(stamp, true);
                    var entries = HarmonyLib.Traverse.Create(market).Property("Entries").GetValue() as System.Collections.IList;
                    object twin = Entry(taken, 100);
                    entries.Add(twin);
                    string next = Patch_PM_Market_UniqueId.UniqueId(stamp, true);
                    entries.Remove(twin);
                    bool distinct = named && !string.IsNullOrEmpty(next) && next != taken && Patch_PM_Market_UniqueId.UniqueId(stamp, true) == taken;
                    bool ok = Patch_PM_Market_Payout.Hooked && rerunKeeps && holds && paySettled && payBack && savedThenLeft && collected && ledger && deferred && sold && unmarkedKept && relisted && keptOpen && distinct
                              && forcedOnce && atLoad && loadsServerCopy;
                    return (ok, $"offline payout redirected={Patch_PM_Market_Payout.Hooked}, still after a second pass={rerunKeeps}; held only for a client that marks={holds}; payment settled by the save after its mark={paySettled}; owed back when the session ended first={payBack}; settled by a save written before the end={savedThenLeft}; "
                              + $"kept owed while the login was held={heldKept}, paid out once admitted={collected};offline seller owed {Owed(sh)} via the ledger, file left at {fileAfter}={ledger}; "
                              + $"sale held for the buyer's save={deferred}, then paid={sold}; an unmarked sale outlives the buyer's save={unmarkedKept}; listings back unpaid when the buyer left={relisted}; a listing RWT could not save stays owed to the market={keptOpen}; a listing made in a taken millisecond gets its own name={distinct} (RWT's naming replaced={named}); "
                              + $"payer and buyer load the server's copy after an undo until a save from it arrives={forcedOnce}; a login decides an earlier session's payment before its save goes out={atLoad}; RWT's save step asks Colony Nexus={loadsServerCopy}");
                }
                finally
                {
                    KmhRwtMarket.Buyer = null;
                    h.UnpatchAll(h.Id);
                    if (actions != null && a0 == null) actions.SetValue(null, null);
                    marketPath?.SetValue(null, mp0);
                    Master.UsersPath = u0; Master.SavesPath = s0;
                    HarmonyLib.AccessTools.Property(typeof(Master), "MarketFile").SetValue(null, m0);
                    Features.Transfers.KmhRwtTransfers.ResetForTest();
                    try { Directory.Delete(dir, true); } catch (Exception) { }
                }
            });

            Check("Large packets: a negative length is refused before RWT allocates, and large reads share one budget that a finished read gives back", () =>
            {
                const int M = 1024 * 1024;
                var h = new HarmonyLib.Harmony("kmh.selftest.packet-budget");
                try
                {
                    h.CreateClassProcessor(typeof(Patch_Network_LargePackets)).Patch();
                    h.CreateClassProcessor(typeof(Patch_Listener_ReadBudget)).Patch();
                    var c = new ServerClient(null, null, createListener: false);
                    c.GetData<UserFile>(new UserFile { Username = "selftest_budget" });
                    SubProtocol.KmhHandshakeHandler.StoreClientCaps(c, new[] { SubProtocol.KmhClientCapabilities.LargePackets });
                    object negative = Patch_Network_LargePackets.Target().Invoke(null, new object[] { c, BitConverter.GetBytes(-5) });
                    object big = Patch_Network_LargePackets.Target().Invoke(null, new object[] { c, BitConverter.GetBytes(20 * M) });
                    long taken = Patch_Network_LargePackets.InFlight;
                    typeof(Patch_Listener_ReadBudget).GetMethod("Finalizer", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
                    bool given = Patch_Network_LargePackets.InFlight == 0 && Patch_Listener_ReadBudget.Active();
                    bool first = Patch_Network_LargePackets.TryReserve(60L * M, 50);
                    bool[] other = new bool[2];
                    var t = new System.Threading.Thread(() =>
                    {
                        other[0] = Patch_Network_LargePackets.TryReserve(80L * M, 50);
                        other[1] = Patch_Network_LargePackets.TryReserve(60L * M, 50);
                        Patch_Network_LargePackets.ReleaseMine();
                    });
                    t.Start();
                    t.Join();
                    long held = Patch_Network_LargePackets.InFlight;
                    Patch_Network_LargePackets.ReleaseMine();
                    long after = Patch_Network_LargePackets.InFlight;
                    bool lone = Patch_Network_LargePackets.TryReserve(Patch_Network_LargePackets.Budget + M, 50);
                    Patch_Network_LargePackets.ReleaseMine();
                    bool ok = negative is false && big is true && taken == 20L * M && given && first && !other[0] && other[1] && held == 60L * M && after == 0 && lone && Patch_Network_LargePackets.InFlight == 0;
                    return (ok, $"negative length passed {negative}; a 20 MiB read took {taken / M} MiB and its end gave it back {given}; 60 MiB {first}, then 80 MiB more waited out {!other[0]}, 60 MiB more fit {other[1]}, held after the other thread finished {held / M} MiB, after release {after}, one read over the budget alone {lone}");
                }
                catch (TargetInvocationException e) { return (false, $"threw {e.InnerException?.GetType().Name}: {e.InnerException?.Message}"); }
                finally { Patch_Network_LargePackets.ReleaseMine(); h.UnpatchAll(h.Id); }
            });

            Check("Map objects: a record's owner is the player who sent it, and a reset player's quest-site records are moved aside, not deleted, leaving settlements and other players' records", () =>
            {
                PropertyInfo dirProp = HarmonyLib.AccessTools.Property(typeof(Master), "WorldObjectsPath");
                string dir = Path.Combine(Path.GetTempPath(), "kmh-selftest-ghosts-" + Guid.NewGuid().ToString("N")), d0 = (string)dirProp.GetValue(null);
                Directory.CreateDirectory(dir);
                try
                {
                    dirProp.SetValue(null, dir);
                    string ext = RwtPackets.Ext;
                    File.WriteAllText(Path.Combine(dir, "11" + ext), "{\"Type\":1,\"Tile\":11,\"Owner\":\"selftest_gone\"}");
                    File.WriteAllText(Path.Combine(dir, "12" + ext), "{\"Type\":1,\"Tile\":12,\"Owner\":\"selftest_stays\"}");
                    File.WriteAllText(Path.Combine(dir, "13" + ext), "{\"Type\":0,\"Tile\":13,\"Owner\":\"selftest_gone\"}");
                    int listed = KmhRwtGhosts.Sites(dir).Count;
                    typeof(Patch_PM_Saves_ResetDropsSiteRecords).GetMethod("Postfix", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { "selftest_gone" });
                    bool moved = !File.Exists(Path.Combine(dir, "11" + ext)) && Directory.GetFiles(Path.Combine(dir, KmhRwtGhosts.RemovedFolder), "11" + ext, SearchOption.AllDirectories).Length == 1;
                    bool kept = File.Exists(Path.Combine(dir, "12" + ext)) && File.Exists(Path.Combine(dir, "13" + ext));
                    Type fileType = RwtFile("FL_WorldObject");
                    object rec = Activator.CreateInstance(fileType);
                    HarmonyLib.Traverse.Create(rec).Property("Owner").SetValue("selftest_someone_else");
                    var c = new ServerClient(null, null, createListener: false);
                    c.GetData<UserFile>(new UserFile { Username = "selftest_sender" });
                    typeof(Patch_PM_WorldObject_StampOwner).GetMethod("Prefix", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { c, rec });
                    string owner = HarmonyLib.Traverse.Create(rec).Property("Owner").GetValue() as string;
                    return (listed == 2 && moved && kept && owner == "selftest_sender", $"quest-site records listed {listed} of 2, reset player's moved aside {moved}, others kept {kept}, owner stamped '{owner}'");
                }
                finally { dirProp.SetValue(null, d0); Directory.Delete(dir, true); }
            });

            Check("Connections: \"X has left\" is not posted while X has a live session again, and is posted otherwise", () =>
            {
                var c = new ServerClient(null, null, createListener: false);
                c.GetData<UserFile>(new UserFile { Username = "selftest_rejoined" });
                MethodInfo pre = typeof(Patch_PM_Chat_LeftAfterRejoin).GetMethod("Prefix", BindingFlags.NonPublic | BindingFlags.Static);
                bool Posts(string text) => (bool)pre.Invoke(null, new object[] { new object[] { text } });
                try
                {
                    Network.ServerClients.TryAdd(c, -1);
                    bool back = !Posts("selftest_rejoined" + Patch_PM_Chat_LeftAfterRejoin.LeftSuffix);
                    bool gone = Posts("selftest_away" + Patch_PM_Chat_LeftAfterRejoin.LeftSuffix);
                    bool other = Posts("Server restarts in 5 minutes");
                    bool parse = Patch_PM_Chat_LeftAfterRejoin.LeftName("A b has left the server!") == "A b" && Patch_PM_Chat_LeftAfterRejoin.LeftName(" has left the server!") == null;
                    bool hooked = Patch_ServerNetwork_DropFromReplaced.Target() != null && HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(Patch_ServerNetwork_DropFromReplaced));
                    return (back && gone && other && parse && hooked, $"held back while back {back}, posted when gone {gone}, other notices {other}, name read {parse}, packets from closing sessions dropped on RWT's dispatch {hooked}");
                }
                finally { Network.ServerClients.TryRemove(c, out _); }
            });

            Check("World lists: road, river and map-object edits wait for logins' reads of those lists and logins for them, logins run together and get copies, the rest of a login holds nothing, released even when RWT throws", () =>
            {
                List<MethodBase> writes = Patch_RwtWorldLists_Lock.Targets().ToList(), reads = Patch_RwtWorldLists_Read.Targets().ToList();
                const BindingFlags S = BindingFlags.NonPublic | BindingFlags.Static;
                Type w = typeof(Patch_RwtWorldLists_Lock), r = typeof(Patch_RwtWorldLists_Read);
                MethodInfo wPre = w.GetMethod("Prefix", S), wFin = w.GetMethod("Finalizer", S);
                MethodInfo rPre = r.GetMethod("Prefix", S), rPost = r.GetMethod("Postfix", S), rFin = r.GetMethod("Finalizer", S);
                var gate = Patch_RwtWorldLists_Lock.Gate;
                bool Other(Func<bool> enter, Action exit) => System.Threading.Tasks.Task.Run(() => { if (!enter()) return false; exit(); return true; }).Result;
                bool names = writes.Count == 3 && writes.All(m => m.Name == "Receive")
                             && reads.Select(m => m.Name).OrderBy(n => n).SequenceEqual(new[] { "GetAllRivers", "GetAllRoads", "GetAllWorldObjects" });
                if (!names) return (false, $"writes {string.Join(", ", writes.Select(m => m.DeclaringType?.Name + "." + m.Name))}; reads {string.Join(", ", reads.Select(m => m.DeclaringType?.Name + "." + m.Name))}");
                var h = new HarmonyLib.Harmony("kmh.selftest.world-lists");
                MethodBase send = HarmonyLib.AccessTools.Method(HarmonyLib.AccessTools.TypeByName("RTServer.Managers.GlobalDataManager"), "SendServerGlobalData");
                bool Has(MethodBase m, Func<HarmonyLib.Patches, IEnumerable<HarmonyLib.Patch>> kind, Type by)
                    => HarmonyLib.Harmony.GetPatchInfo(m) is HarmonyLib.Patches pi && kind(pi).Any(p => p.owner == h.Id && p.PatchMethod.DeclaringType == by);
                bool hooked, sendFree;
                try
                {
                    // Bound as at boot, so a renamed RWT method or a patch Harmony cannot apply fails here.
                    bool atBoot = HarmonyLib.GeneralExtensions.HasHarmonyAttribute(r) && HarmonyLib.GeneralExtensions.HasHarmonyAttribute(w);
                    h.CreateClassProcessor(r).Patch();
                    h.CreateClassProcessor(w).Patch();
                    hooked = atBoot && reads.All(m => Has(m, pi => pi.Prefixes, r) && Has(m, pi => pi.Postfixes, r) && Has(m, pi => pi.Finalizers, r))
                             && writes.All(m => Has(m, pi => pi.Prefixes, w) && Has(m, pi => pi.Finalizers, w));
                    sendFree = send != null && !Has(send, pi => pi.Prefixes, r) && !Has(send, pi => pi.Prefixes, w);
                }
                catch (Exception e) { return (false, $"Harmony could not apply the world-list patches: {e.GetType().Name}: {e.Message}"); }
                finally { h.UnpatchAll(h.Id); }
                try
                {
                    object[] login = { false };
                    rPre.Invoke(null, login);
                    bool reading = gate.IsReadLockHeld;
                    bool secondLogin = Other(() => gate.TryEnterReadLock(0), gate.ExitReadLock);
                    bool editIn = Other(() => gate.TryEnterWriteLock(0), gate.ExitWriteLock);
                    var live = new List<int> { 1, 2 };
                    object[] got = { login[0], live };
                    rPost.Invoke(null, got);
                    live.Add(3);
                    bool copied = got[1] is List<int> c && !ReferenceEquals(c, live) && c.Count == 2;
                    object passed = rFin.Invoke(null, new object[] { login[0], new InvalidOperationException("selftest") });
                    bool released = !gate.IsReadLockHeld;
                    object[] edit = { false };
                    wPre.Invoke(null, edit);
                    bool writing = gate.IsWriteLockHeld;
                    bool loginIn = Other(() => gate.TryEnterReadLock(0), gate.ExitReadLock);
                    wFin.Invoke(null, new object[] { edit[0], null });
                    bool editReleased = !gate.IsWriteLockHeld;
                    bool ok = hooked && sendFree && reading && secondLogin && !editIn && copied && released && passed is InvalidOperationException
                              && writing && !loginIn && editReleased;
                    return (ok, $"hooked {hooked}, login send itself unlocked {sendFree}; login reads {reading}, a second login in at once {secondLogin}, an edit in during a login {editIn}, list copied {copied}, released after a throw {released}, throw passed on {passed is InvalidOperationException}; edit exclusive {writing}, a login in during an edit {loginIn}, released {editReleased}");
                }
                // A broken release fails this check only; left held, it would hang every later one on the lock.
                finally { while (gate.IsReadLockHeld) gate.ExitReadLock(); while (gate.IsWriteLockHeld) gate.ExitWriteLock(); }
            });

            Check("RWT files: a rewrite replaces the file in one step and leaves no temporary copy, writing that copy beside the real Assets folder or, if that cannot be written, beside the file", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "kmh-selftest-atomic-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                string assets0 = Master.AssetsPath;
                KmhRwtFiles.ResetForTest();
                try
                {
                    string f = Path.Combine(dir, "a.json");
                    File.WriteAllText(f, "old");
                    KmhRwtFiles.WriteText(f, "new");
                    string tmp = Path.Combine(dir, ".kmh-tmp");
                    bool plain = File.ReadAllText(f) == "new" && (!Directory.Exists(tmp) || Directory.GetFiles(tmp).Length == 0);

                    string data = Path.Combine(dir, "srv"), app = Path.Combine(dir, "app");
                    Directory.CreateDirectory(Path.Combine(data, "Assets", "Users"));
                    Directory.CreateDirectory(app);
                    string linked = Path.Combine(app, "Assets"), how = "symlink";
                    try { Directory.CreateSymbolicLink(linked, Path.Combine(data, "Assets")); }
                    catch (Exception) when (OperatingSystem.IsWindows())
                    {
                        how = "junction";
                        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linked}\" \"{Path.Combine(data, "Assets")}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
                            p.WaitForExit(10000);
                    }
                    bool linkMade = Directory.Exists(Path.Combine(linked, "Users"));
                    Master.AssetsPath = linkMade ? linked : Path.Combine(data, "Assets");
                    string u = Path.Combine(Master.AssetsPath, "Users", "u.json");
                    File.WriteAllText(u, "old");
                    KmhRwtFiles.WriteText(u, "new");
                    string beside = Path.Combine(data, ".kmh-tmp");
                    bool usedBeside = Directory.Exists(beside) && Directory.GetFiles(beside).Length == 0 && !Directory.Exists(Path.Combine(app, ".kmh-tmp"));
                    bool real = usedBeside && File.ReadAllText(u) == "new" && KmhRwtFiles.TempDir(Path.GetDirectoryName(u)) == beside;

                    string data2 = Path.Combine(dir, "ro");
                    Directory.CreateDirectory(Path.Combine(data2, "Assets", "Users"));
                    File.WriteAllText(Path.Combine(data2, ".kmh-tmp"), "a file where the folder would go");
                    Master.AssetsPath = Path.Combine(data2, "Assets");
                    string u2 = Path.Combine(data2, "Assets", "Users", "u.json");
                    File.WriteAllText(u2, "old");
                    string fallback;
                    try { KmhRwtFiles.WriteText(u2, "new"); fallback = Directory.Exists(Path.Combine(data2, "Assets", "Users", ".kmh-tmp")) ? File.ReadAllText(u2) : "wrong folder"; }
                    catch (Exception ex) { fallback = ex.GetType().Name; }

                    bool ok = plain && real && fallback == "new";
                    return (ok, $"plain rewrite {plain}; under Assets ({(linkMade ? how : "no link could be made")}) copy beside the real Assets {real}; that folder not writable: {fallback}");
                }
                finally
                {
                    Master.AssetsPath = assets0;
                    KmhRwtFiles.ResetForTest();
                    try { string j = Path.Combine(dir, "app", "Assets"); if (Directory.Exists(j)) Directory.Delete(j); } catch (Exception) { }
                    Directory.Delete(dir, true);
                }
            });

            Check("Connections: a handshake that arrives before RWT has set the connection's listener waits for it instead of dropping the login, and one that finds it set does not wait", () =>
            {
                MethodBase target = Patch_PM_Handshake_WaitForListener.Target();
                bool atBoot = HarmonyLib.GeneralExtensions.HasHarmonyAttribute(typeof(Patch_PM_Handshake_WaitForListener));
                PropertyInfo prop = typeof(ServerClient).GetProperty("Listener", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object listener = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(prop.PropertyType);
                var early = new ServerClient(null, null, createListener: false);
                int w0 = Patch_PM_Handshake_WaitForListener.Waited;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var set = System.Threading.Tasks.Task.Run(() => { System.Threading.Thread.Sleep(150); prop.SetValue(early, listener); });
                Patch_PM_Handshake_WaitForListener.Prefix(new object[] { early, null });
                long waitedMs = sw.ElapsedMilliseconds;
                set.Wait();
                bool waited = early.Listener != null && waitedMs >= 100 && waitedMs < Patch_PM_Handshake_WaitForListener.MaxWaitMs && Patch_PM_Handshake_WaitForListener.Waited == w0 + 1;
                var ready = new ServerClient(null, null, createListener: false);
                prop.SetValue(ready, listener);
                sw.Restart();
                Patch_PM_Handshake_WaitForListener.Prefix(new object[] { ready, null });
                bool noWait = sw.ElapsedMilliseconds < 50 && Patch_PM_Handshake_WaitForListener.Waited == w0 + 1;
                bool ok = target != null && atBoot && waited && noWait;
                return (ok, $"RWT's handshake check found {target != null}, applied at boot {atBoot}; early handshake waited {waitedMs} ms and went on with the listener {waited}; listener already set, no wait {noWait}");
            });

            Check("RWT files: a rewrite waits for another thread that has the file open, rather than failing that player's packet", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "kmh-selftest-atomic-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                try
                {
                    string Held(string name, Action<string> write)
                    {
                        string f = Path.Combine(dir, name);
                        File.WriteAllText(f, "old");
                        var reader = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read);
                        var release = System.Threading.Tasks.Task.Run(() => { System.Threading.Thread.Sleep(150); reader.Dispose(); });
                        string error = null;
                        try { write(f); } catch (Exception ex) { error = ex.GetType().Name; }
                        release.Wait();
                        return error ?? File.ReadAllText(f);
                    }
                    string Stuck(string name, Action<string> write)
                    {
                        string f = Path.Combine(dir, name);
                        File.WriteAllText(f, "old");
                        using (new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read))
                            try { write(f); return "written"; } catch (Exception ex) { return "failed:" + File.ReadAllText(f) + ":" + ex.GetType().Name; }
                    }
                    string user = Held("user.json", f => KmhRwtFiles.WriteText(f, "new"));
                    string save = Held("save.mpk", f => KmhPlayerSaves.WriteAtomically(f, System.Text.Encoding.UTF8.GetBytes("new")));
                    string userStuck = Stuck("user2.json", f => KmhRwtFiles.WriteText(f, "new"));
                    string saveStuck = Stuck("save2.mpk", f => KmhPlayerSaves.WriteAtomically(f, System.Text.Encoding.UTF8.GetBytes("new")));
                    bool leftovers = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length != 4;
                    bool ok = user == "new" && save == "new" && userStuck.StartsWith("failed:old:", StringComparison.Ordinal) && saveStuck.StartsWith("failed:old:", StringComparison.Ordinal) && !leftovers;
                    return (ok, $"user file '{user}', player save '{save}'; held throughout: user file {userStuck}, player save {saveStuck}; temp files left {leftovers}");
                }
                finally { Directory.Delete(dir, true); }
            });

            Check("RWT files: a read that meets another thread's swap is read again rather than dropping the player, and only RWT methods that change nothing before their last read are retried", () =>
            {
                List<MethodInfo> readers = KmhRwtReads.Readers();
                // Sending a save in parts opens the file once and takes long; the swap itself waits for that instead.
                bool login = new[] { "GetAllUserFiles", "GetUserFileFromName", "SendSaveToClient", "GetAllSettlements", "SendWorld", "LoadOrCreateUserFile" }
                    .All(n => (n == "SendSaveToClient" && KmhSplitSaves.Active) || readers.Any(m => m.Name == n));
                bool noWriters = !readers.Any(m => m.Name == "CreateArchive" || m.Name.StartsWith("Save", StringComparison.Ordinal));
                bool prepared = new[] { typeof(Patch_RwtReads_SwapRetry), typeof(Patch_RwtReads_SwapRetryVoid) }
                    .All(p => p.GetMethod("Prepare", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null) is true);
                string dir = Path.Combine(Path.GetTempPath(), "kmh-selftest-swap-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                var h = new HarmonyLib.Harmony("kmh.selftest.swap-retry");
                try
                {
                    string f = Path.Combine(dir, "user.json");
                    File.WriteAllText(f, "ok");
                    h.Patch(typeof(KmhRwtLoginGuardSelfTest).GetMethod(nameof(ReadForSwapTest), BindingFlags.NonPublic | BindingFlags.Static),
                            finalizer: new HarmonyLib.HarmonyMethod(typeof(Patch_RwtReads_SwapRetry).GetMethod("Finalizer", BindingFlags.NonPublic | BindingFlags.Static)));
                    int before = KmhRwtReads.Retried;
                    var held = new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    var free = System.Threading.Tasks.Task.Run(() => { System.Threading.Thread.Sleep(120); held.Dispose(); });
                    string got;
                    try { got = ReadForSwapTest(f); } catch (Exception ex) { got = ex.GetType().Name; }
                    free.Wait();
                    int retried = KmhRwtReads.Retried - before;
                    before = KmhRwtReads.Retried;
                    string missing;
                    try { missing = ReadForSwapTest(Path.Combine(dir, "absent")); } catch (Exception ex) { missing = ex.GetType().Name; }
                    bool notSwap = missing == nameof(FileNotFoundException) && KmhRwtReads.Retried == before;
                    string stuck;
                    using (new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        try { stuck = ReadForSwapTest(f); } catch (IOException ex) { stuck = KmhRwtReads.IsSwap(ex) ? "gave up" : ex.GetType().Name; }
                    MethodBase M(string n) => typeof(KmhRwtLoginGuardSelfTest).GetMethod(n, BindingFlags.NonPublic | BindingFlags.Static);
                    KmhRwtReads.CodeForTest = typeof(KmhRwtLoginGuardSelfTest).Assembly;
                    bool judged;
                    try
                    {
                        judged = KmhRwtReads.RereadSafe(M(nameof(ReadForSwapTest))) && KmhRwtReads.RereadSafe(M(nameof(SwapReadThenNote)))
                                 && !KmhRwtReads.RereadSafe(M(nameof(SwapNoteThenRead))) && !KmhRwtReads.RereadSafe(M(nameof(SwapWriteThenRead)))
                                 && !KmhRwtReads.RereadSafe(M(nameof(SwapCallWriterThenRead))) && KmhRwtReads.RereadSafe(M(nameof(SwapCallPureThenRead)));
                    }
                    finally { KmhRwtReads.CodeForTest = null; }
                    bool ok = login && noWriters && prepared && judged && got == "ok" && retried > 0 && notSwap && stuck == "gave up";
                    return (ok, $"{readers.Count} RWT readers, login ones found {login}, none that write {noWriters}, patches ready {prepared}; read-only, read-then-change kept and change-then-read, write, writer call left alone {judged}; "
                              + $"held 120 ms read '{got}' after {retried} retries; a missing file not retried {notSwap}; held throughout {stuck}; readers {string.Join(" ", readers.Select(m => m.DeclaringType?.Name + "." + m.Name))}");
                }
                finally { h.UnpatchAll(h.Id); Directory.Delete(dir, true); }
            });
#endif
            return r;
        }

#if RWT_RT
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static string ReadForSwapTest(string path) => File.ReadAllText(path);

        private static int _swapProbe;
        private static string SwapReadThenNote(string path) { string s = File.ReadAllText(path); _swapProbe++; return s; }
        private static string SwapNoteThenRead(string path) { _swapProbe++; return File.ReadAllText(path); }
        private static string SwapWriteThenRead(string path) { File.WriteAllText(path, "x"); return File.ReadAllText(path); }
        private static void SwapWriter(string path) => File.AppendAllText(path, "x");
        private static int SwapPure(string path) => path.Length;
        private static string SwapCallWriterThenRead(string path) { SwapWriter(path); return File.ReadAllText(path); }
        private static string SwapCallPureThenRead(string path) => SwapPure(path) > 0 ? File.ReadAllText(path) : "";
#endif
    }
}
