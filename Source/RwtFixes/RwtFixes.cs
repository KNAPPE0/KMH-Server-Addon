using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using RTNetwork.Components;
using RTNetwork.Packets;
using RTServer.Commands;
using RTServer.Core;
using RTServer.Hooks.TCPNetwork;
using RTServer.Managers;
using RTServer.Misc;
using RTServer.PacketManagers;
using RTShared.Commands;
using RTShared.Details.Planet;
using RTShared.Files.Default;
using RTShared.Files.Guilds;
using RTShared.Files.Player;
using RTShared.Misc;

namespace KMHServerAddon.RwtFixes
{
    public static class Fixes
    {
        internal static Harmony H;
        internal static Action<string> Log = s => { };

        public static void Install(Action<string> log)
        {
            Log = log;
            H = new Harmony("knappe.kmh.rwtfixes");
            var parts = new (string, Action)[]
            {
                ("account names", Accounts.Install), ("damaged files", Damaged.Install), ("guilds", Guilds.Install), ("sites", Sites.Install),
                ("world setup", World.Install), ("backups", Backups.Install), ("bans", Bans.Install), ("missing players and settlements", Missing.Install),
                ("aid", Aid.Install), ("maps", Maps.Install), ("joining", Joining.Install), ("shared lists", Shared.Install), ("caravans", Caravans.Install), ("mod settings", Mods.Install),
            };
            var off = new List<string>();
            foreach ((string name, Action install) in parts)
                try { install(); } catch (Exception e) { off.Add($"{name} ({e.Message})"); }
            log($"{parts.Length - off.Count} of {parts.Length} parts on" + (off.Count == 0 ? "" : "; off: " + string.Join(", ", off)));
        }

        internal static MethodInfo M(Type t, string name) => AccessTools.DeclaredMethod(t, name) ?? throw new MissingMethodException(t.Name, name);
        private static HarmonyMethod Mine(Type t, string name, int priority) => name == null ? null : new HarmonyMethod(AccessTools.Method(t, name)) { priority = priority };
        internal static void Hook(Type mine, MethodInfo target, string pre = null, string post = null, string fin = null, string il = null, int priority = Priority.Normal)
            => H.Patch(target, Mine(mine, pre, priority), Mine(mine, post, priority), Mine(mine, il, priority), Mine(mine, fin, priority));

        // From 26.12.31.1 a save arrives in parts; only the last one completes it.
        private static readonly PropertyInfo Part = AccessTools.Property(typeof(PKT_Save), "PSavePart");
        internal static bool WholeSave(PKT_Save data)
        {
            object part = Part?.GetValue(data);
            return part == null || AccessTools.Property(part.GetType(), "IsLastPart").GetValue(part) is true;
        }

        internal static FL_Player User(ServerClient c) => c?.GetData<FL_Player>();
        internal static ServerClient Online(string user) => user != null && UserManager.CheckIfUserIsConnected(user) ? ServerNetwork.GetConnectedClientFromUsername(user) : null;

        internal static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code, MethodInfo from, MethodInfo to)
        {
            int n = 0;
            var all = code.ToList();
            foreach (CodeInstruction c in all) if (c.Calls(from)) { c.operand = to; n++; }
            if (n == 0) throw new InvalidOperationException(from.Name + " not found");
            return all;
        }
    }

    internal static class Accounts
    {
        private static readonly AccessTools.FieldRef<FL_Player, Semaphore> Lock = AccessTools.FieldRefAccess<FL_Player, Semaphore>("<SavingSemaphore>k__BackingField");

        internal static void Install()
        {
            Fixes.Hook(typeof(Accounts), Fixes.M(typeof(FL_Player), "SaveUserFile"), pre: nameof(Save));
            Fixes.Hook(typeof(Accounts), Fixes.M(typeof(PM_Login), "TryLogin"), pre: nameof(CheckName), priority: Priority.High);
        }

        private static bool Save(FL_Player __instance)
        {
            Semaphore gate = Lock(__instance);
            gate.WaitOne();
            try
            {
                string own = Path.Combine(CommonValues.ServerUsersPath, __instance.Hash + ".json");
                Serializer.SerializeToFile(own, __instance);
                if (!Inside(__instance.Username)) return false;
                string old = Path.Combine(CommonValues.ServerUsersPath, __instance.Username + ".json");
                if (old == own || !File.Exists(old)) return false;
                FL_Player was = Serializer.SerializeFromFile<FL_Player>(old);
                if (was != null && was.Username == __instance.Username && (string.IsNullOrEmpty(was.Hash) || was.Hash == __instance.Hash)) File.Delete(old);
            }
            finally { gate.Release(); }
            return false;
        }

        private static bool CheckName(ServerClient client, PKT_Login packet)
        {
            string name = packet?.Username;
            bool known = !string.IsNullOrWhiteSpace(name) && UserManager.CheckIfUserExists(packet);
            if (Inside(name) && !LooksLikeHash(name) && (known || name.Length <= 64)) return true;
            Fixes.Log($"refused a login: the account name is not usable ({(name ?? "").Length} characters, from {client.IP})");
            PM_Login.DenyConnectionWithReason(client, PKT_Login.LoginResponse.Invalid);
            return false;
        }

        private static bool LooksLikeHash(string s) => s.Length == 64 && s.All(Uri.IsHexDigit);

        internal static bool Inside(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) || name.Contains('/') || name.Contains('\\') || name.Contains(':')) return false;
            string root = Path.GetFullPath(CommonValues.ServerUsersPath);
            try { return Path.GetDirectoryName(Path.GetFullPath(Path.Combine(root, name + ".json"))) == root.TrimEnd(Path.DirectorySeparatorChar); }
            catch (Exception) { return false; }
        }
    }

    internal static class Damaged
    {
        internal static void Install() => Fixes.Hook(typeof(Damaged), Fixes.M(typeof(Program), "LoadFiles"), pre: nameof(Check));

        internal static void Check()
        {
            var single = new List<string>();
            foreach (string n in new[] { "ServerConfig", "StorytellerConfig", "ScenarioConfig", "ModConfig", "DifficultyConfig", "PasswordConfig", "BackupConfig", "ChatConfig" }) single.Add(Path.Combine(Master.ConfigsPath, n + ".json"));
            single.Add(Path.Combine(Master.ConfigsPath, "PasswordConfig.bin"));
            foreach (string n in new[] { "WorldValuesFile", "IPBans", "Leaderboard", "Roads", "Rivers" }) single.Add(Path.Combine(Master.AssetsPath, n + ".json"));
            single.AddRange(Directory.GetFiles(Master.ActionsPath, "*.json"));
            foreach (string f in single.Where(File.Exists).Where(Bad))
            {
                string aside = Aside(f);
                if (Restore(f)) { Fixes.Log($"{Path.GetFileName(f)} was damaged and came back from the last backup; the damaged one is {aside}"); continue; }
                File.Copy(aside, f, true);
                throw new InvalidDataException($"{f} is damaged and no backup has a good copy. Repair or remove it, then start the server again.");
            }
            foreach (string dir in new[] { Master.UsersPath, Master.SettlementsPath, Master.SitesPath, Master.GuildsPath, Master.MarketPath, Master.WorldObjectsPath, Master.EventsPath })
                foreach (string f in Directory.GetFiles(dir, "*.json").Where(Bad))
                {
                    string aside = Aside(f);
                    Fixes.Log(Restore(f) ? $"{Path.GetFileName(f)} was damaged and came back from the last backup; the damaged one is {aside}"
                                         : $"{Path.GetFileName(f)} was damaged and no backup has it; it would have stopped every login, so it was moved to {aside}");
                }
        }

        private static bool Bad(string f)
        {
            try { return !Good(File.ReadAllText(f)); } catch (IOException) { return false; }
        }

        private static bool Good(string text)
        {
            try { return JToken.Parse(text).Type != JTokenType.Null; } catch (Newtonsoft.Json.JsonException) { return false; }
        }

        private static string Aside(string f)
        {
            string to = Path.Combine(Master.MainPath, "Damaged", DateTime.Now.ToString("yyyyMMdd-HHmmss"), Path.GetRelativePath(Master.MainPath, f));
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            File.Move(f, to, true);
            return to;
        }

        private static bool Restore(string f)
        {
            string entry = Path.GetRelativePath(Master.MainPath, f).Replace('\\', '/');
            foreach (string zip in Directory.GetFiles(Master.BackupServerPath, "*.zip").OrderByDescending(File.GetLastWriteTimeUtc))
                try
                {
                    using ZipArchive a = ZipFile.OpenRead(zip);
                    ZipArchiveEntry e = a.Entries.FirstOrDefault(x => x.FullName.Replace('\\', '/') == entry);
                    if (e == null) continue;
                    using var r = new StreamReader(e.Open());
                    string text = r.ReadToEnd();
                    if (!Good(text)) continue;
                    File.WriteAllText(f, text);
                    return true;
                }
                catch (InvalidDataException) { }
            return false;
        }
    }

    internal static class Guilds
    {
        private static readonly ConcurrentDictionary<string, string> Invited = new ConcurrentDictionary<string, string>();

        internal static void Install()
        {
            Type pm = typeof(PM_Guilds);
            Fixes.Hook(typeof(Guilds), Fixes.M(pm, "Create"), pre: nameof(BeforeCreate), il: nameof(FullNameHash));
            Fixes.Hook(typeof(Guilds), Fixes.M(pm, "Delete"), pre: nameof(NeedsGuild));
            Fixes.Hook(typeof(Guilds), Fixes.M(pm, "InviteMember"), pre: nameof(BeforeInvite), post: nameof(AfterInvite));
            Fixes.Hook(typeof(Guilds), Fixes.M(pm, "AddMember"), pre: nameof(BeforeJoin));
            foreach (string s in new[] { "RemoveMember", "PromoteMember", "DemoteMember" }) Fixes.Hook(typeof(Guilds), Fixes.M(pm, s), pre: nameof(NeedsMember));
        }

        private static FL_Guild Of(ServerClient c)
        {
            FL_Player p = Fixes.User(c);
            FL_Guild g = string.IsNullOrEmpty(p?.GuildHash) ? null : GuildManagerH.GetGuildFromHash(p.GuildHash);
            return g != null && GuildManagerH.CheckIfUserIsInGuild(g, p.Username) ? g : null;
        }

        private static bool Refuse(ServerClient c) { ResponseShortcutManager.SendUnavailablePacket(c); return false; }

        private static bool BeforeCreate(ServerClient client, PKT_PlayerGuild packet) => packet?.Guild == null || Of(client) != null ? Refuse(client) : true;
        private static bool NeedsGuild(ServerClient client) => Of(client) != null || Refuse(client);
        private static bool BeforeInvite(ServerClient client, PKT_PlayerGuild packet) => Of(client) != null && PM_Settlements.GetSettlementFileFromTile(packet.DataInt) != null || Refuse(client);

        private static void AfterInvite(ServerClient client, PKT_PlayerGuild packet)
        {
            string user = PM_Settlements.GetSettlementFileFromTile(packet.DataInt)?.Username;
            FL_Guild mine = Of(client);
            if (user != null && mine != null && packet.Guild != null && packet.Guild.Hash == mine.Hash) Invited[user] = mine.Hash;
        }

        private static bool BeforeJoin(ServerClient client, PKT_PlayerGuild packet)
        {
            FL_Player p = Fixes.User(client);
            string hash = packet?.Guild?.Hash;
            if (p == null || hash == null || Of(client) != null || !Invited.TryRemove(new KeyValuePair<string, string>(p.Username, hash)) || GuildManagerH.GetGuildFromHash(hash) == null) return Refuse(client);
            return true;
        }

        private static bool NeedsMember(ServerClient client, PKT_PlayerGuild packet)
        {
            FL_Guild g = Of(client);
            string user = PM_Settlements.GetSettlementFileFromTile(packet.DataInt)?.Username;
            return g != null && user != null && GuildManagerH.CheckIfUserIsInGuild(g, user) && UserManager.GetUserFileFromName(user) != null || Refuse(client);
        }

        private static IEnumerable<CodeInstruction> FullNameHash(IEnumerable<CodeInstruction> code)
            => Fixes.Swap(code, AccessTools.Method(typeof(Hasher), "GetHashFromString"), AccessTools.Method(typeof(Guilds), nameof(NameHash)));

        public static string NameHash(object name, bool plain)
            => name.ToString().All(char.IsAscii) ? Hasher.GetHashFromString(name, plain) : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToString())));
    }

    internal static class Sites
    {
        internal static void Install()
        {
            Type pm = typeof(PM_Sites);
            Fixes.Hook(typeof(Sites), Fixes.M(pm, "GetAllSites"), pre: nameof(All));
            Fixes.Hook(typeof(Sites), Fixes.M(pm, "DestroySite"), pre: nameof(BeforeDestroy));
            Fixes.Hook(typeof(Sites), Fixes.M(pm, "ManageWorker"), pre: nameof(NeedsSite));
            Fixes.Hook(typeof(Sites), Fixes.M(pm, "RetrieveWorker"), pre: nameof(NeedsSite));
            Fixes.Hook(typeof(Sites), Fixes.M(pm, "AddNewSite"), pre: nameof(BeforeBuild));
        }

        private static bool All(ref List<FL_Site> __result)
        {
            var colors = new Dictionary<string, byte>();
            var list = new List<FL_Site>();
            foreach (string path in Directory.GetFiles(Master.SitesPath))
            {
                FL_Site site = Serializer.SerializeFromFile<FL_Site>(path);
                if (site == null) continue;
                string owner = site.Username ?? "";
                if (!colors.TryGetValue(owner, out byte color)) colors[owner] = color = UserManager.GetUserFileFromName(owner)?.Customizations?.SettlementIconColor ?? 0;
                site.IconColor = color;
                list.Add(site);
            }
            __result = list;
            return false;
        }

        private static FL_Site At(PKT_Site p) => p?.File == null ? null : PM_Sites.GetAllSites().FirstOrDefault(s => s.Tile == p.File.Tile);

        private static bool BeforeDestroy(ServerClient client, PKT_Site siteData)
        {
            if (At(siteData) != null) return true;
            if (siteData?.File != null) client.Listener.EnqueuePacket(PacketHeader.Site, siteData);
            return false;
        }

        private static bool NeedsSite(ServerClient client, PKT_Site packet)
        {
            if (At(packet) != null) return true;
            ResponseShortcutManager.SendUnavailablePacket(client);
            return false;
        }

        private static bool BeforeBuild(ServerClient client, PKT_Site siteData)
        {
            if (siteData?.File != null && !PM_Settlements.CheckIfTileIsInUse(siteData.File.Tile) && At(siteData) == null) return true;
            ResponseShortcutManager.SendUnavailablePacket(client);
            return false;
        }
    }

    internal static class World
    {
        private static bool _roads, _objects;

        internal static void Install()
        {
            Fixes.Hook(typeof(World), Fixes.M(typeof(PM_Roads), "AddRoadsBulk"), pre: nameof(BeforeRoads));
            Fixes.Hook(typeof(World), Fixes.M(typeof(PM_Rivers), "AddRiversBulk"), pre: nameof(BeforeRivers));
            Fixes.Hook(typeof(World), Fixes.M(typeof(PM_WorldObject), "AddAllWorldObjects"), pre: nameof(BeforeObjects));
            Fixes.Hook(typeof(World), Fixes.M(typeof(PM_WorldObject), "AddWorldObject"), pre: nameof(BeforeObject), priority: Priority.High);
            Fixes.Hook(typeof(World), Fixes.M(typeof(PM_World), "ReceiveWorld"), il: nameof(EmptyIsFine));
        }

        private static bool New => Master.WorldValues == null && !PM_World.CheckIfWorldExists();
        private static void BeforeRoads() { if (!New) return; lock (Master.RoadFile.Roads) Master.RoadFile.Roads.Clear(); _roads = true; }
        private static void BeforeRivers() { if (New) lock (Master.RiverFile.Rivers) Master.RiverFile.Rivers.Clear(); }

        private static void BeforeObjects()
        {
            if (!New) return;
            foreach (string f in Directory.GetFiles(Master.WorldObjectsPath, "*.json")) File.Delete(f);
            _objects = true;
        }

        private static bool BeforeObject(ServerClient client, FL_WorldObject file) => client != null || !File.Exists(Path.Combine(Master.WorldObjectsPath, file.Tile + ".json"));

        private static IEnumerable<CodeInstruction> EmptyIsFine(IEnumerable<CodeInstruction> code)
            => Fixes.Swap(Fixes.Swap(code, AccessTools.Method(typeof(PM_Roads), "GetAllRoads"), AccessTools.Method(typeof(World), nameof(Roads))),
                          AccessTools.Method(typeof(PM_WorldObject), "GetAllWorldObjects"), AccessTools.Method(typeof(World), nameof(Objects)));

        public static List<RoadDetail> Roads() { List<RoadDetail> r = PM_Roads.GetAllRoads(); return r.Count == 0 && _roads ? new List<RoadDetail> { new RoadDetail() } : r; }
        public static List<FL_WorldObject> Objects() { List<FL_WorldObject> o = PM_WorldObject.GetAllWorldObjects(); return o.Count == 0 && _objects ? new List<FL_WorldObject> { new FL_WorldObject() } : o; }
    }

    internal static class Backups
    {
        private static bool _done;

        internal static void Install()
        {
            Fixes.Hook(typeof(Backups), Fixes.M(typeof(BackupManager), "CreateArchive"), pre: nameof(Archive));
            Fixes.Hook(typeof(Backups), Fixes.M(typeof(BackupManager), "BackupServer"), pre: nameof(AlreadyDone));
            Fixes.Hook(typeof(Backups), Fixes.M(typeof(CMD_ResetServer), "Action"), pre: nameof(BeforeReset), priority: Priority.High);
            Fixes.Hook(typeof(Backups), Fixes.M(typeof(BackupManager), "StartFeature"), pre: nameof(BeforeTimer));
        }

        // 0 hours would write backups without a pause until the disk is full.
        private static void BeforeTimer() { if (Master.BackupConfig.IntervalHours < 1) Master.BackupConfig.IntervalHours = 1; }

        private static bool Archive(List<string> files, string toPath)
        {
            string part = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(toPath)), Path.GetFileName(toPath) + ".part");
            var missed = new List<string>();
            try
            {
                using (var zip = new FileStream(part, FileMode.Create))
                using (var archive = new ZipArchive(zip, ZipArchiveMode.Create))
                    foreach (string file in files)
                    {
                        byte[] data = Read(file, out bool gone);
                        if (data == null) { if (!gone) missed.Add(Path.GetFileName(file)); continue; }
                        ZipArchiveEntry e = archive.CreateEntry(Path.GetRelativePath(Master.MainPath, file).Replace('\\', '/'));
                        using Stream s = e.Open();
                        s.Write(data, 0, data.Length);
                    }
                File.Move(part, toPath, true);
            }
            finally { if (File.Exists(part)) File.Delete(part); }
            if (missed.Count > 0) Printer.Warning($"The backup is complete except for {missed.Count} file(s) another program holds: {string.Join(", ", missed.Take(5))}");
            return false;
        }

        private static byte[] Read(string file, out bool gone)
        {
            gone = false;
            for (int i = 0; ; i++)
                try
                {
                    using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var m = new MemoryStream();
                    f.CopyTo(m);
                    return m.ToArray();
                }
                catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException) { gone = true; return null; }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { if (i == 4) return null; Thread.Sleep(100); }
        }

        private static string[] Zips() => Directory.Exists(Master.BackupServerPath) ? Directory.GetFiles(Master.BackupServerPath) : new string[0];

        private static bool AlreadyDone() { if (!_done) return true; _done = false; return false; }

        private static bool BeforeReset()
        {
            var before = new HashSet<string>(Zips());
            BackupManager.BackupServer();
            if (Zips().Any(f => !before.Contains(f))) { _done = true; return true; }
            Printer.Error("The server was NOT reset: the backup before it failed, and a reset deletes everything.");
            return false;
        }
    }

    internal static class Bans
    {
        internal static void Install() => Fixes.Hook(typeof(Bans), Fixes.M(typeof(UserManager), "BanPlayerFromName"), pre: nameof(Ban));

        private static bool Ban(string username)
        {
            FL_Player file = UserManager.GetUserFileFromName(username);
            if (file == null) { Printer.Warning($"User '{username}' was not found"); return false; }
            if (file.IsBanned) { Printer.Warning($"User '{file.Username}' is already banned from the server"); return false; }
            ServerClient[] live = ServerNetwork.GetConnectedClients().Where(c => Fixes.User(c)?.Username == file.Username).ToArray();
            foreach (ServerClient c in live) Fixes.User(c).UpdateBan(true);
            if (live.Length == 0) file.UpdateBan(true);
            foreach (ServerClient c in live) c.Listener.MarkForDisconnect();
            Printer.Warning($"User '{file.Username}' has been banned from the server");
            return false;
        }
    }

    internal static class Missing
    {
        internal static void Install()
        {
            Fixes.Hook(typeof(Missing), Fixes.M(typeof(PM_Information), "Receive"), pre: nameof(LoggedIn), priority: Priority.First);
            Fixes.Hook(typeof(Missing), Fixes.M(typeof(PM_Information), "SendInformation"), pre: nameof(BeforeInfo));
            Fixes.Hook(typeof(Missing), Fixes.M(typeof(PM_Events), "SendEvent"), pre: nameof(BeforeEvent));
            Fixes.Hook(typeof(Missing), Fixes.M(typeof(PM_Synchronous), "TryStartSynchronousSession"), pre: nameof(BeforeAsk));
            Fixes.Hook(typeof(Missing), Fixes.M(typeof(PM_Synchronous), "AcceptSynchronousSession"), pre: nameof(BeforeAccept));
            Fixes.Hook(typeof(Missing), Fixes.M(typeof(PM_Synchronous), "RejectSynchronousSession"), pre: nameof(BeforeReject));
        }

        private static bool LoggedIn(ServerClient client)
        {
            if (Fixes.User(client) != null) return true;
            client.Listener.MarkForDisconnect();
            return false;
        }

        private static bool BeforeInfo(ServerClient client, PKT_Information data)
        {
            if (PM_Settlements.GetSettlementFileFromTile(data.SettlementTile) != null) return true;
            ResponseShortcutManager.SendUnavailablePacket(client);
            return false;
        }

        private static bool BeforeEvent(ServerClient client, PKT_Event packet)
        {
            if (PM_Settlements.GetSettlementFileFromTile(packet.ToTile) != null) return true;
            packet.CurrentStepMode = PKT_Event.StepMode.Recover;
            client.Listener.EnqueuePacket(PacketHeader.Event, packet);
            return false;
        }

        // By type: RWT 26.12.31.1 renamed these parameters and dropped one of them.
        private static bool Partner(object[] args) => args.OfType<PKT_Synchronous>().FirstOrDefault() is PKT_Synchronous d
            && ServerNetwork.GetConnectedClientFromUsername(PM_Settlements.GetSettlementFileFromTile(d.ToTile)?.Username ?? "\0") != null;
        private static bool Gone(ServerClient client) { ResponseShortcutManager.SendUserUnavailablePacket(client); return false; }
        private static bool BeforeAsk(ServerClient client, object[] __args) => Partner(__args) && PM_Settlements.GetSettlementFileFromUsername(Fixes.User(client)?.Username) != null || Gone(client);
        private static bool BeforeAccept(ServerClient client, object[] __args) => Partner(__args) || Gone(client);
        private static bool BeforeReject(object[] __args) => Partner(__args);
    }

    internal static class Aid
    {
        private sealed class Sent { public string From, To; public ServerClient Session; public PKT_Aid Data; public bool Saved; }
        public sealed class Return { public string User { get; set; } public int FromTile { get; set; } public int ToTile { get; set; } public string HumanData { get; set; } }

        private static readonly object Gate = new object();
        private static readonly List<Sent> Open = new List<Sent>();
        private static readonly Dictionary<string, ServerClient> Handed = new Dictionary<string, ServerClient>();
        private static string Folder => Path.Combine(Master.AssetsPath, "AidReturns");

        internal static void Install()
        {
            Fixes.Hook(typeof(Aid), Fixes.M(typeof(PM_Aid), "Receive"), pre: nameof(Receive));
            Fixes.Hook(typeof(Aid), Fixes.M(typeof(PM_Saves), "ReceiveSaveFromClient"), post: nameof(AfterSave));
            Fixes.Hook(typeof(Aid), Fixes.M(typeof(InformationDisplayer), "DisplayDisconnect"), post: nameof(AfterLeave));
            foreach (Type t in new[] { typeof(PM_Sites), typeof(PM_Caravan), typeof(PM_WorldObject) }) Fixes.Hook(typeof(Aid), Fixes.M(t, "Receive"), post: nameof(InGame));
        }

        private static void Give(ServerClient c, PKT_Aid d, PKT_Aid.AidStepMode step)
            => c.Listener.EnqueuePacket(PacketHeader.Aid, new PKT_Aid { StepMode = step, FromTile = d.FromTile, ToTile = d.ToTile, HumanData = d.HumanData });

        private static bool Receive(ServerClient client, byte[] bytes)
        {
            FL_Player me = Fixes.User(client);
            if (me == null) { client.Listener.MarkForDisconnect(); return false; }
            PKT_Aid data = Serializer.ConvertBytesToObject<PKT_Aid>(bytes);
            if (data.StepMode == PKT_Aid.AidStepMode.Send) { Ask(client, me, data); return false; }
            if (data.StepMode != PKT_Aid.AidStepMode.Accept && data.StepMode != PKT_Aid.AidStepMode.Reject) return false;
            Sent sent;
            lock (Gate) { sent = Open.FirstOrDefault(s => s.To == me.Username && s.Data.HumanData == data.HumanData); if (sent != null) Open.Remove(sent); }
            if (sent != null) Answer(sent, data.StepMode == PKT_Aid.AidStepMode.Accept);
            return false;
        }

        private static void Ask(ServerClient client, FL_Player me, PKT_Aid data)
        {
            string to = PM_Settlements.GetSettlementFileFromTile(data.ToTile)?.Username;
            ServerClient target = to == null || to == me.Username ? null : Fixes.Online(to);
            if (target == null || string.IsNullOrEmpty(data.HumanData) || !FL_PlayerCooldown.CheckIfCanAid(me, Master.ActionConfigs.AidAction)) { Give(client, data, PKT_Aid.AidStepMode.Reject); return; }
            lock (Gate) Open.Add(new Sent { From = me.Username, To = to, Session = client, Data = data });
            Give(target, data, PKT_Aid.AidStepMode.Receive);
            me.Cooldowns.SetAidTimer(me);
        }

        private static void Answer(Sent s, bool accepted)
        {
            ServerClient now = Fixes.Online(s.From);
            if (now == s.Session && now != null) { Give(now, s.Data, accepted ? PKT_Aid.AidStepMode.Accept : PKT_Aid.AidStepMode.Reject); return; }
            if (accepted || !s.Saved) return;
            Directory.CreateDirectory(Folder);
            Serializer.SerializeToFile(Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".json"), new Return { User = s.From, FromTile = s.Data.FromTile, ToTile = s.Data.ToTile, HumanData = s.Data.HumanData });
        }

        private static void AfterSave(ServerClient client, PKT_Save data)
        {
            if (!Fixes.WholeSave(data)) return;
            lock (Gate)
            {
                foreach (Sent s in Open.Where(s => s.Session == client)) s.Saved = true;
                foreach (string f in Handed.Where(h => h.Value == client).Select(h => h.Key).ToList()) { Handed.Remove(f); File.Delete(f); }
            }
            InGame(client);
        }

        private static void InGame(ServerClient client)
        {
            string user = Fixes.User(client)?.Username;
            if (user == null || !Directory.Exists(Folder)) return;
            lock (Gate)
                foreach (string f in Directory.GetFiles(Folder, "*.json"))
                {
                    if (Handed.TryGetValue(f, out ServerClient had) && had == client) continue;
                    Return r = Serializer.SerializeFromFile<Return>(f);
                    if (r?.User != user) continue;
                    Handed[f] = client;
                    Give(client, new PKT_Aid { FromTile = r.FromTile, ToTile = r.ToTile, HumanData = r.HumanData }, PKT_Aid.AidStepMode.Reject);
                }
        }

        private static void AfterLeave(ServerClient client)
        {
            string user = Fixes.User(client)?.Username;
            if (user == null || Fixes.Online(user) != null) return;
            List<Sent> unanswered;
            lock (Gate) { unanswered = Open.Where(s => s.To == user).ToList(); foreach (Sent s in unanswered) Open.Remove(s); }
            foreach (Sent s in unanswered) Answer(s, false);
        }
    }

    internal static class Maps
    {
        internal static void Install() => Fixes.Hook(typeof(Maps), Fixes.M(typeof(PM_Map), "SaveUserMap"), pre: nameof(NeedsColony));

        private static bool NeedsColony(ServerClient client, PKT_Map data)
        {
            if (PM_Settlements.GetSettlementFileFromTile(data.Tile) != null) return true;
            if (Fixes.User(client) != null) PM_Leaderboard.UpdateLeaderboard(client, data.Wealth);
            return false;
        }
    }

    internal static class Joining
    {
        internal static void Install() => Fixes.Hook(typeof(Joining), Fixes.M(typeof(ServerNetwork), "ListenForNewClients"), fin: nameof(KeepListening));

        private static Exception KeepListening(Exception __exception)
        {
            if (__exception == null) return null;
            Printer.Warning($"A connection failed while it was accepted ({__exception.GetType().Name}); the server keeps listening.");
            Thread.Sleep(100);
            return null;
        }
    }

    internal static class Shared
    {
        private static readonly object Pollution = new object(), Scores = new object();

        internal static void Install()
        {
            Fixes.Hook(typeof(Shared), Fixes.M(typeof(PM_Pollution), "AddPollutionToTile"), pre: nameof(PollutionIn), fin: nameof(PollutionOut));
            Fixes.Hook(typeof(Shared), Fixes.M(typeof(PM_Leaderboard), "UpdateLeaderboard"), pre: nameof(ScoresIn), fin: nameof(ScoresOut));
        }

        private static bool PollutionIn(PKT_Pollution data, out bool __state)
        {
            __state = Master.WorldValues != null && data?.Pollution != null;
            if (__state) Monitor.Enter(Pollution);
            return __state;
        }

        private static void PollutionOut(bool __state) { if (__state) Monitor.Exit(Pollution); }
        private static void ScoresIn() => Monitor.Enter(Scores);
        private static void ScoresOut() => Monitor.Exit(Scores);
    }

    // A required mod the player's list does not name throws inside RWT, and the player is dropped without being told why.
    internal static class Mods
    {
        internal static void Install() => Fixes.Hook(typeof(Mods), Fixes.M(typeof(PM_Mods), "CheckForModConfigs"), fin: nameof(After));

        private static Exception After(ServerClient client, Exception __exception, ref bool __result)
        {
            if (__exception == null) return null;
            Printer.Warning($"{Fixes.User(client)?.Username}'s mod settings could not be compared with the server's ({__exception.GetType().Name}); they are told so.");
            PM_Login.DenyConnectionWithReason(client, PKT_Login.LoginResponse.ModConfigs);
            __result = true;
            return null;
        }
    }

    internal static class Caravans
    {
        private static readonly ConcurrentDictionary<ServerClient, ConcurrentDictionary<int, FL_Caravan>> Known = new ConcurrentDictionary<ServerClient, ConcurrentDictionary<int, FL_Caravan>>();

        internal static void Install()
        {
            Fixes.Hook(typeof(Caravans), Fixes.M(typeof(PM_Caravan), "AddCaravan"), post: nameof(Seen));
            Fixes.Hook(typeof(Caravans), Fixes.M(typeof(PM_Caravan), "MoveCaravan"), post: nameof(Seen));
            Fixes.Hook(typeof(Caravans), Fixes.M(typeof(PM_Caravan), "RemoveCaravan"), post: nameof(Left));
            Fixes.Hook(typeof(Caravans), Fixes.M(typeof(InformationDisplayer), "DisplayDisconnect"), post: nameof(AfterLeave));
        }

        private static void Seen(ServerClient client, FL_Caravan file) { if (file != null) Known.GetOrAdd(client, _ => new ConcurrentDictionary<int, FL_Caravan>())[file.ID] = file; }
        private static void Left(ServerClient client, FL_Caravan file) { if (file != null && Known.TryGetValue(client, out var mine)) mine.TryRemove(file.ID, out _); }

        private static void AfterLeave(ServerClient client)
        {
            if (!Known.TryRemove(client, out var mine)) return;
            string user = Fixes.User(client)?.Username;
            if (user == null || Fixes.Online(user) != null) return;
            foreach (FL_Caravan c in mine.Values) PM_Caravan.RemoveCaravan(client, c);
        }
    }
}
