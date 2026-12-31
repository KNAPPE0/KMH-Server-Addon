using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using KMHServerAddon.Diagnostics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

#if RWT_RT
namespace KMHServerAddon.Maintenance
{
    // RWT 26.11.21.1 finds saves and guild files by hash and migrates neither: a returning player gets a new colony, and the old save is deleted on the next upload.
    internal static class RwtHashKeyMigration
    {
        internal sealed class Outcome
        {
            public int Saves, Guilds, Parked, GuildLinks;
            public readonly List<string> Failures = new List<string>();
            public int Pending => Saves + Guilds + Parked + GuildLinks;
        }

        private static Type RwtType(string name) => typeof(UserFile).Assembly.GetType(name, throwOnError: false);

        internal static bool RwtKeysByHash => RwtType("RTShared.Files.Default.FL_Guild")?.GetProperty("Hash") != null;

        // RWT 26.11.21.1 (1) reads a player's and a site's guild from GuildHash and moves nothing over from GuildName.
        internal static bool RwtGuildLinksByHash => RwtType("RTShared.Files.Player.FL_Player")?.GetProperty("GuildHash") != null;

        internal static Func<string, string> RwtHasher()
        {
            MethodInfo m = RwtType("RTShared.Misc.Hasher")?.GetMethod("GetHashFromString", new[] { typeof(object), typeof(bool) });
            return m == null ? null : s => (string)m.Invoke(null, new object[] { s, true });
        }

        // The RWT releases whose save and guild layout this rename was checked against; another may key them differently.
        internal static readonly string[] CheckedRwt = { "26.11.21.1", "26.12.24.1", "26.12.31.1" };

        internal static string RwtVersion => RwtType("RTShared.Misc.CommonValues")?.GetField("ExecutableVersion")?.GetRawConstantValue() as string ?? "";

        internal static bool RunAtBoot() => RunAtBoot(RwtVersion);

        internal static bool RunAtBoot(string rwtVersion, string parkDir = null)
        {
            if (!RwtKeysByHash) return true;
            bool checkedLayout = Array.IndexOf(CheckedRwt, rwtVersion) >= 0;
            Outcome o = Run(Master.UsersPath, Master.SavesPath, Master.GuildsPath,
                            parkDir ?? Path.Combine(Persistence.KmhDataPaths.Folder, "RwtLegacyFiles"), RwtHasher(), apply: checkedLayout,
                            sitesDir: Master.SitesPath, guildLinksByHash: RwtGuildLinksByHash);
            if (!checkedLayout)
            {
                if (o.Pending == 0 && o.Failures.Count == 0) return true;
                ServerLog.Error($"RWT files: RWT {rwtVersion} is not a release this Colony Nexus checked the save rename against, and {o.Saves + o.Parked} save(s), {o.Guilds} RWT guild(s) and {o.GuildLinks} guild link(s) still use the old names - not starting, and nothing was changed. Start once with RWT 26.11.21.1, or update Colony Nexus.");
                return false;
            }
            if (o.Pending > 0)
                ServerLog.Info($"RWT files: {o.Saves} save(s) and {o.Guilds} RWT guild(s) renamed to the names this RWT looks for, {o.GuildLinks} player or site guild link(s) given the guild's hash; {o.Parked} older copy(ies) kept in KMH-Data/RwtLegacyFiles.");
            foreach (string f in o.Failures) ServerLog.Error($"RWT files: {f}");
            return o.Failures.Count == 0;
        }

        internal static Outcome Run(string usersDir, string savesDir, string guildsDir, string parkDir, Func<string, string> hasher, bool apply = true,
                                    string sitesDir = null, bool guildLinksByHash = false)
        {
            var o = new Outcome();
            if (Directory.Exists(usersDir) && Directory.Exists(savesDir))
            {
                var accounts = new List<(string Name, string Hash)>();
                foreach (string userPath in Directory.GetFiles(usersDir, "*.json"))
                {
                    try
                    {
                        JObject user = JObject.Parse(File.ReadAllText(userPath));
                        accounts.Add(((string)user["Username"], (string)user["Hash"]));
                    }
                    catch (Exception ex) { ServerLog.Warn($"RWT files: skipped unreadable account file {Path.GetFileName(userPath)} ({ex.GetType().Name})."); }
                }
                // Exact names only: on a case-insensitive disk "Bob" must never take "bob.json".
                var saveNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (string p in Directory.GetFiles(savesDir, "*.json")) saveNames.Add(Path.GetFileName(p));
                var refused = new HashSet<string>(StringComparer.Ordinal);
                foreach ((string name, string hash) in accounts)
                {
                    if (!SafeName(name) || !saveNames.Contains(name + ".json")) continue;
                    int owners = 0;
                    foreach ((string other, _) in accounts) if (string.Equals(other, name, StringComparison.Ordinal)) owners++;
                    if (owners > 1) { if (refused.Add(name)) o.Failures.Add($"{owners} account files are named {name}, so whose save Saves/{name}.json is cannot be told - not starting; remove the stale account file."); continue; }
                    if (!SafeName(hash)) { o.Failures.Add($"{name}'s account has no hash, so RWT cannot keep its save Saves/{name}.json - not starting."); continue; }
                    string legacy = Path.Combine(savesDir, name + ".json"), keyed = Path.Combine(savesDir, hash + ".json");
                    if (string.Equals(legacy, keyed, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!apply) { if (File.Exists(keyed)) o.Parked++; else o.Saves++; continue; }
                    try
                    {
                        if (File.Exists(keyed)) { Park(legacy, Path.Combine(parkDir, "Saves")); o.Parked++; ServerLog.Warn($"RWT files: {name} has saves under both names; kept the account one, moved the older one to KMH-Data/RwtLegacyFiles/Saves."); }
                        else { File.Move(legacy, keyed); o.Saves++; ServerLog.Info($"RWT files: {name}'s save renamed to its account file name."); }
                    }
                    catch (Exception ex) { o.Failures.Add($"could not rename {name}'s save ({ex.GetType().Name}: {ex.Message}) - not starting, or RWT would give {name} a new colony."); }
                }
            }

            if (Directory.Exists(guildsDir))
                foreach (string guildPath in Directory.GetFiles(guildsDir, "*.json"))
                {
                    try
                    {
                        JObject guild = JObject.Parse(File.ReadAllText(guildPath));
                        string name = (string)guild["Name"];
                        if (!string.IsNullOrEmpty((string)guild["Hash"]) || string.IsNullOrEmpty(name)) continue;
                        if (!apply) { o.Guilds++; continue; }
                        if (hasher == null) { o.Failures.Add($"RWT guild '{name}' needs a hash, and this RWT build's hasher was not found."); continue; }
                        string hash = hasher(name), keyed = Path.Combine(guildsDir, hash + ".json");
                        if (File.Exists(keyed)) { Park(guildPath, Path.Combine(parkDir, "Guilds")); o.Parked++; ServerLog.Warn($"RWT files: guild '{name}' exists under both names; kept the hashed one."); continue; }
                        guild["Hash"] = hash;
                        WriteDurably(keyed + ".kmh-tmp", keyed, guild.ToString(), overwrite: false);
                        File.Delete(guildPath);
                        o.Guilds++;
                        ServerLog.Info($"RWT files: guild '{name}' given its hash and file name.");
                    }
                    catch (Exception ex) { o.Failures.Add($"could not migrate RWT guild file {Path.GetFileName(guildPath)} ({ex.GetType().Name}: {ex.Message}) - not starting, or its members would lose it."); }
                }

            if (guildLinksByHash)
            {
                LinkGuildsByHash(usersDir, Path.Combine(parkDir, "Users"), hasher, apply, o);
                LinkGuildsByHash(sitesDir, Path.Combine(parkDir, "Sites"), hasher, apply, o);
            }
            return o;
        }

        // Adds GuildHash next to the GuildName it is taken from; GuildName stays until RWT (1) saves the file again.
        private static void LinkGuildsByHash(string dir, string parkDir, Func<string, string> hasher, bool apply, Outcome o)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            foreach (string path in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    JObject file;
                    using (var reader = new JsonTextReader(new StringReader(File.ReadAllText(path))) { DateParseHandling = DateParseHandling.None })
                        file = JObject.Load(reader);
                    string name = (string)file["GuildName"];
                    if (string.IsNullOrEmpty(name) || !string.IsNullOrEmpty((string)file["GuildHash"])) continue;
                    if (!apply) { o.GuildLinks++; continue; }
                    if (hasher == null) { o.Failures.Add($"{Path.GetFileName(path)} is in RWT guild '{name}', and this RWT build's hasher was not found."); continue; }
                    Directory.CreateDirectory(parkDir);
                    string kept = Path.Combine(parkDir, Path.GetFileName(path));
                    if (!File.Exists(kept)) File.Copy(path, kept);
                    file["GuildHash"] = hasher(name);
                    WriteDurably(path + ".kmh-tmp", path, file.ToString(), overwrite: true);
                    o.GuildLinks++;
                }
                catch (Exception ex) { o.Failures.Add($"could not link {Path.GetFileName(path)} to its RWT guild ({ex.GetType().Name}: {ex.Message}) - not starting, or it would lose the guild."); }
            }
        }

        // On disk before the rename, as JsonFileStore writes: a power cut must not leave an RWT player, site or guild file empty.
        private static void WriteDurably(string tmp, string path, string text, bool overwrite)
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                byte[] bytes = new System.Text.UTF8Encoding(false).GetBytes(text);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite);
        }

        private static bool SafeName(string s)
            => !string.IsNullOrEmpty(s) && s.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && s != "." && s != "..";

        private static void Park(string file, string dir)
        {
            Directory.CreateDirectory(dir);
            string to = Path.Combine(dir, Path.GetFileName(file));
            if (File.Exists(to)) to = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(file)}.{DateTime.UtcNow:yyyyMMddHHmmss}.json");
            File.Move(file, to);
        }
    }
}
#endif
