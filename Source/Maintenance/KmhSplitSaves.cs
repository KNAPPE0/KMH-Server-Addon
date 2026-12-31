#if RWT_RT
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using KMHServerAddon.Diagnostics;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Maintenance
{
    // RWT 26.12.31.1 keeps saves as plain .rws and sends them in parts; before it kept them packed as .json and sent them whole.
    // It hands a leftover .json out unread, which the player's game cannot load, so each save is carried over when it is next needed.
    internal static class KmhSplitSaves
    {
        private static readonly Type Save = AccessTools.TypeByName("RTNetwork.Packets.PKT_Save");
        private static readonly PropertyInfo Part = Save == null ? null : AccessTools.Property(Save, "PSavePart");
        private static readonly PropertyInfo Last = Part == null ? null : AccessTools.Property(Part.PropertyType, "IsLastPart");
        private static readonly FieldInfo Stream = AccessTools.Field(typeof(ServerClient), "FStream");
        internal const string Plain = ".rws", Packed = ".json", Temp = ".temp";

        internal static bool Active => Last != null && Stream != null;
        internal static string Ext => Active ? Plain : SubProtocol.Patches.RwtPackets.Ext;

        // One upload is many packets here; only the last one puts the save in place.
        internal static bool Finishes(object[] args)
        {
            if (!Active) return true;
            object part = args?.Where(a => Save.IsInstanceOfType(a)).Select(a => Part.GetValue(a)).FirstOrDefault();
            return part == null || Last.GetValue(part) is true;
        }

        private static string Base(ServerClient client)
        {
            string hash = client?.GetData<UserFile>()?.Hash;
            return string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(Master.SavesPath) ? null : Path.Combine(Master.SavesPath, hash);
        }

        internal static bool Has(ServerClient client)
        {
            string b = Base(client);
            if (b == null) return false;
            // An upload cut off by a crash; RWT counts it as a save and then finds none to send.
            if (Stream.GetValue(client) == null) Drop(b + Temp);
            return File.Exists(b + Plain) || File.Exists(b + Packed);
        }

        // Returns false when the player's save exists but cannot be read at all.
        internal static bool Ready(ServerClient client)
        {
            string b = Base(client);
            if (b == null) return true;
            string to = b + (Active ? Plain : Packed), from = b + (Active ? Packed : Plain);
            if (!File.Exists(from) || (File.Exists(to) && File.GetLastWriteTimeUtc(to) >= File.GetLastWriteTimeUtc(from))) return true;
            byte[] save = Unpack(File.ReadAllBytes(from));
            if (save == null) return File.Exists(to);
            KmhPlayerSaves.WriteAtomically(to, Active ? save : Pack(save));
            KmhPlayerSaves.TakeWrittenClocks(out _, out _);
            ServerLog.Info($"Saves: {client.GetData<UserFile>().Username}'s save was carried over to the form RWT {RwtCompat.ExecutableVersion} reads ({save.Length / 1048576f:0.0} MB); the old file stays beside it until the next upload.");
            return true;
        }

        private static MethodInfo Codec(string name)
            => AccessTools.GetDeclaredMethods(AccessTools.TypeByName("RTShared.Misc.Serializer")).First(m => m.Name == name && m.IsGenericMethodDefinition).MakeGenericMethod(typeof(byte[]));

        private static byte[] Call(MethodInfo m, byte[] bytes) => (byte[])m.Invoke(null, m.GetParameters().Length == 2 ? new object[] { bytes, true } : new object[] { bytes });
        internal static byte[] Pack(byte[] save) => Call(Codec("ConvertObjectToBytes"), save);

        // Packed by RWT's serializer from 26.11, zipped or plain before; null when it is none of these or not a save.
        internal static byte[] Unpack(byte[] b)
        {
            try
            {
                if (b.Length > 2 && b[0] >= 0xc4 && b[0] <= 0xc9) b = Call(Codec("ConvertBytesToObject"), b);
                if (b != null && b.Length > 2 && b[0] == 0x1f && b[1] == 0x8b)
                    using (var zip = new GZipStream(new MemoryStream(b), CompressionMode.Decompress))
                    using (var to = new MemoryStream()) { zip.CopyTo(to); b = to.ToArray(); }
                return b != null && Encoding.UTF8.GetString(b, 0, Math.Min(b.Length, 512)).Contains("<savegame") ? b : null;
            }
            catch (Exception e) when (e is TargetInvocationException || e is InvalidDataException || e is IOException) { return null; }
        }

        // The connection is gone: an upload it left half done holds its file open, and the next login could not write over it.
        internal static void Left(ServerClient client)
        {
            if (!Active || client == null) return;
            if (Stream.GetValue(client) is FileStream open)
            {
                Stream.SetValue(client, null);
                try { open.Dispose(); } catch (IOException) { }
                string b = Base(client);
                if (b != null && open.Name.EndsWith(Temp, StringComparison.Ordinal)) Drop(b + Temp);
            }
        }

        internal static void Drop(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { ServerLog.Debug($"Saves: {Path.GetFileName(path)} is in use."); }
        }

        // RWT 26.12.31.1 stores the server password under a new name and would start open to everyone.
        internal static void KeepPassword(string configs)
        {
            string old = Path.Combine(configs ?? "", "PasswordConfig.json"), now = Path.Combine(configs ?? "", "PasswordConfig.bin");
            Type file = AccessTools.TypeByName("RTServer.Files.FL_PasswordConfig");
            if (file == null || AccessTools.Property(file, "File") == null || File.Exists(now) || !File.Exists(old)) return;
            string hash = (string)JObject.Parse(File.ReadAllText(old))["Password"];
            if (string.IsNullOrEmpty(hash)) return;
            File.WriteAllText(now, new JObject { ["File"] = new JObject { ["HashedPassword"] = hash } }.ToString());
            ServerLog.Info("Password: the server password was carried over to the file this RWT reads.");
        }
    }

    [HarmonyPatch]
    internal static class Patch_PM_Saves_CarryOver
    {
        internal static MethodBase Target() => Patch_PM_Saves_ReceiveSave.Target() is MethodBase m ? AccessTools.Method(m.DeclaringType, "SendSaveToClient") : null;
        private static bool Prepare() => Target() != null;
        private static MethodBase TargetMethod() => Target();

        [HarmonyPrefix, HarmonyPriority(Priority.High)]
        private static bool Prefix(ServerClient client)
        {
            SubProtocol.Patches.Patch_PM_Saves_ServerCopy.NewLoad();
            try { if (KmhSplitSaves.Ready(client)) return true; }
            catch (Exception e) { ServerLog.Error("Saves: carrying a save over failed", e); }
            string user = client.GetData<UserFile>()?.Username;
            // With this RWT setting the player's own copy loads, and the server's is only a fallback.
            if (Traverse.Create(AccessTools.Property(typeof(Master), "ServerConfig")?.GetValue(null)).Property("UseClientSave").GetValue() is true)
            {
                ServerLog.Warn($"Saves: {user}'s save on the server could not be read; they load the copy on their own computer.");
                return true;
            }
            ServerLog.Error($"Saves: {user}'s save on the server could not be read, so it was not sent and nothing was changed. Put a good copy into Saves.");
            client.Listener?.MarkForDisconnect();
            return false;
        }
    }

    [HarmonyPatch]
    internal static class Patch_PM_Saves_HasSave
    {
        private static MethodBase TargetMethod() => AccessTools.Method(Patch_PM_Saves_ReceiveSave.Target()?.DeclaringType, "CheckIfUserHasSave");
        private static bool Prepare() => KmhSplitSaves.Active && TargetMethod() != null;

        [HarmonyPrefix]
        private static bool Prefix(ServerClient client, ref bool __result) { __result = KmhSplitSaves.Has(client); return false; }
    }

    // RWT's reset removes only the old kind of save, so a player who resets would get the same colony back.
    [HarmonyPatch]
    internal static class Patch_PM_Saves_Reset
    {
        private static MethodBase TargetMethod() => AccessTools.Method(Patch_PM_Saves_ReceiveSave.Target()?.DeclaringType, "ResetPlayerData");
        private static bool Prepare() => KmhSplitSaves.Active && TargetMethod()?.GetParameters().Length == 2;

        [HarmonyPostfix]
        private static void Postfix(string __1)
        {
            string hash = (RwtCompat.UserStoreMethod("GetUserFileFromName", 1)?.Invoke(null, new object[] { __1 }) as UserFile)?.Hash;
            if (string.IsNullOrEmpty(hash)) return;
            KmhSplitSaves.Drop(Path.Combine(Master.SavesPath, hash + KmhSplitSaves.Plain));
        }
    }

    // And its per-player backup, taken right before that reset, leaves the save out.
    [HarmonyPatch]
    internal static class Patch_BackupManager_NewSaves
    {
        private static MethodBase TargetMethod() => AccessTools.Method("RTServer.Managers.BackupManager:CreateArchive");
        private static bool Prepare() => KmhSplitSaves.Active && TargetMethod() != null;

        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        private static void Prefix(List<string> __0)
        {
            foreach (string user in __0.Where(f => Path.GetDirectoryName(f) == Master.UsersPath).ToList())
            {
                string save = Path.Combine(Master.SavesPath, Path.GetFileNameWithoutExtension(user) + KmhSplitSaves.Plain);
                if (File.Exists(save) && !__0.Contains(save)) __0.Add(save);
            }
        }
    }

    [HarmonyPatch]
    internal static class Patch_InformationDisplayer_UploadLeft
    {
        private static MethodBase TargetMethod() => AccessTools.Method("RTServer.Misc.InformationDisplayer:DisplayDisconnect");
        private static bool Prepare() => KmhSplitSaves.Active && TargetMethod() != null;

        [HarmonyPrefix]
        private static void Prefix(ServerClient __0) => KmhSplitSaves.Left(__0);
    }

    // RWT counts the parts in floats, which drops the last bytes of some saves over 16 MB.
    [HarmonyPatch]
    internal static class Patch_FileSplitter_Count
    {
        private static MethodBase TargetMethod() => AccessTools.Method("RTShared.Misc.FileSplitter:GetSplitCount");
        private static bool Prepare() => TargetMethod() != null;

        [HarmonyPrefix]
        private static bool Prefix(string __0, ref int __result) { __result = (int)((new FileInfo(__0).Length + 524287) / 524288); return false; }
    }
}
#endif
