using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KMHServerAddon.Diagnostics;
using Newtonsoft.Json;

namespace KMHServerAddon.Persistence
{
    internal static class KmhDataIntegrity
    {
        public enum State { Missing, Ok, Empty, Corrupt }

        public sealed class FileStatus
        {
            public string Label;
            public string Path;
            public State  State;
            public bool   Regenerable;
            public bool   AbsentIsNormal;
            public long   Bytes;
            public string Detail = "";
        }

        public sealed class ScanResult
        {
            public List<FileStatus> Files = new List<FileStatus>();
            public List<string> StrayCorruptFiles = new List<string>();
            public List<string> StrayTmpFiles      = new List<string>();
            public int Ok, Missing, Empty, Corrupt;
            public int MissingRequired, MissingOptional;
            // Only a non-regenerable file counts: this is what stops boot backup pruning.
            public bool CriticalDamage;
            public string Summary =>
                $"{Ok} ok, {MissingRequired} required missing, {MissingOptional} optional/lazy absent, {Empty} empty, {Corrupt} corrupt" +
                (StrayCorruptFiles.Count > 0 ? $", {StrayCorruptFiles.Count} salvaged .corrupt file(s)" : "") +
                (StrayTmpFiles.Count > 0 ? $", {StrayTmpFiles.Count} stray .tmp file(s)" : "");
        }

        // At boot this runs before the migration raises the schema, so it reads the schema the data was written under.
        public static ScanResult Scan() => Scan(KmhDataPaths.KnownDataFiles, KmhDataMeta.AppliedConfigSchema);

        internal static ScanResult Scan(IEnumerable<KmhDataPaths.DataFile> files, int dataSchema)
        {
            ScanResult r = new ScanResult();
            foreach (KmhDataPaths.DataFile f in files)
            {
                // A file this build introduced cannot be missing from data an older build wrote; it is written shortly.
                bool notYet = f.SinceSchema > 0 && dataSchema < f.SinceSchema;
                FileStatus fs = new FileStatus { Label = f.Label, Path = f.Path, Regenerable = f.Regenerable,
                                                 AbsentIsNormal = f.AbsentIsNormal || notYet };
                try
                {
                    if (!File.Exists(f.Path))
                    {
                        fs.State = State.Missing; r.Missing++;
                        if (fs.AbsentIsNormal) { fs.Detail = notYet ? "new in this release - written at first start" : "not present - normal for this file"; r.MissingOptional++; }
                        else                   { fs.Detail = "not created yet"; r.MissingRequired++; }
                    }
                    else
                    {
                        fs.Bytes = new FileInfo(f.Path).Length;
                        string error = ParseError(f.Path, out bool empty);
                        if (empty)
                        {
                            fs.State = State.Empty; fs.Detail = "file is empty"; r.Empty++;
                            if (!f.Regenerable) r.CriticalDamage = true;
                        }
                        else if (error == null) { fs.State = State.Ok; fs.Detail = $"{fs.Bytes} bytes"; r.Ok++; }
                        else
                        {
                            fs.State = State.Corrupt; fs.Detail = error; r.Corrupt++;
                            if (!f.Regenerable) r.CriticalDamage = true;
                        }
                    }
                }
                catch (Exception ex) { fs.State = State.Corrupt; fs.Detail = $"read error: {ex.Message}"; r.Corrupt++; if (!f.Regenerable) r.CriticalDamage = true; }
                r.Files.Add(fs);
            }

            try
            {
                if (Directory.Exists(KmhDataPaths.Folder))
                {
                    foreach (string p in Directory.GetFiles(KmhDataPaths.Folder, "*", SearchOption.AllDirectories))
                    {
                        string name = Path.GetFileName(p);
                        if (name.IndexOf(".corrupt-", StringComparison.OrdinalIgnoreCase) >= 0) r.StrayCorruptFiles.Add(p);
                        else if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))      r.StrayTmpFiles.Add(p);
                    }
                }
            }
            catch { /* stray-file sweep is best-effort */ }

            return r;
        }

        // Streamed, not parsed into a DOM that is thrown away. The reader returns false on some truncated files rather
        // than throwing, so every container it opened must also close.
        internal static string ParseError(string path, out bool empty)
        {
            empty = true;
            int depth = 0;
            using (JsonTextReader reader = new JsonTextReader(new StreamReader(path)))
            {
                try
                {
                    while (reader.Read())
                    {
                        empty = false;
                        switch (reader.TokenType)
                        {
                            case JsonToken.StartObject: case JsonToken.StartArray: case JsonToken.StartConstructor: depth++; break;
                            case JsonToken.EndObject: case JsonToken.EndArray: case JsonToken.EndConstructor: depth--; break;
                        }
                    }
                }
                catch (JsonException ex) { empty = false; return Util.KmhJsonText.SafeError(ex); }
            }
            return depth == 0 ? null : "Unexpected end of content - the file is cut short";
        }

        public static void LogScan(ScanResult r)
        {
            // A brand-new server has nothing to lose, and "23 required missing" reads as a fault to its new owner.
            bool fresh = KmhDataMeta.IsFreshInstall && !r.CriticalDamage;

            if (r.CriticalDamage)
                ServerLog.Error($"Data integrity: {r.Summary} - IRREPLACEABLE DATA IS DAMAGED (see below). " +
                                "Restore from KMH-Data-Backups before players reconnect.");
            else if (fresh)
                ServerLog.Diag($"Data integrity: new server - {r.Ok} file(s) in place, the rest are written as each system is first used.");
            else
                ServerLog.Info($"Data integrity: {r.Summary}.");

            if (!fresh)
                foreach (FileStatus fs in r.Files.Where(x => x.State == State.Missing && !x.AbsentIsNormal))
                    ServerLog.Warn($"Data integrity: {fs.Label} ({Path.GetFileName(fs.Path)}) has not been created yet.");

            foreach (FileStatus fs in r.Files.Where(x => x.State == State.Corrupt || x.State == State.Empty))
            {
                string msg = $"Data integrity: {fs.Label} ({Path.GetFileName(fs.Path)}) is {fs.State} - {fs.Detail}.";
                // A config is never overwritten: recovery restores a backup copy that loads, or runs on defaults.
                if (fs.Regenerable) ServerLog.Warn(msg + ((fs.Label ?? "").StartsWith("Config/", StringComparison.Ordinal)
                                                            ? " What happens to it is on the config recovery line below."
                                                            : " It will regenerate from defaults/clients."));
                else                ServerLog.Error(msg + " This is runtime state with no automatic rebuild.");
            }

            if (r.StrayTmpFiles.Count > 0)
                ServerLog.Warn($"Data integrity: {r.StrayTmpFiles.Count} leftover .tmp file(s) from interrupted writes - " +
                               "harmless (canonical files are intact), remove them at your leisure.");
        }
    }
}
