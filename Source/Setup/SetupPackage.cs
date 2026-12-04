using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace KMHServerAddon.Setup
{
    // The Colony Nexus server zip, read into memory once: its checksum is taken from these bytes and everything is
    // unpacked from them, so the file can change on disk afterwards without changing what is installed.
    internal sealed class SetupPackage
    {
        public string FullPath, Name, Sha256, Version;
        private byte[] _bytes;
        private static SetupPackage _loaded;

        public ZipArchive Open() => new ZipArchive(new MemoryStream(_bytes, writable: false), ZipArchiveMode.Read);

        public static SetupPackage Load(string path, Dictionary<string, string> opts, SetupIo io)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new SetupAbort("No Colony Nexus package was given: use --package <the -selfcontained zip>.");
            string full = Path.GetFullPath(path);
            if (_loaded != null && _loaded.FullPath == full) { io.Ok($"{_loaded.Name}: Colony Nexus {_loaded.Version} (checked above)"); return _loaded; }
            if (!File.Exists(full)) throw new SetupAbort($"No file at {path}.");
            var p = new SetupPackage { FullPath = full, Name = Path.GetFileName(full) };
            p._bytes = File.ReadAllBytes(full);
            p.Sha256 = SetupRwt.Sha256Of(p._bytes);
            p.CheckDigest(opts, io);
            p.Version = p.ReadVersion(io);
            return _loaded = p;
        }

        // Against --sha256 and the release's SHA256SUMS beside the zip; any mismatch stops before anything changes.
        private void CheckDigest(Dictionary<string, string> opts, SetupIo io)
        {
            bool verified = false;
            if (opts.TryGetValue("sha256", out string given))
            {
                given = (given ?? "").Trim().ToLowerInvariant();
                if (!Regex.IsMatch(given, "^[0-9a-f]{64}$")) throw new SetupAbort("--sha256 needs the package's SHA-256 checksum (64 hexadecimal characters).");
                if (given != Sha256) throw new SetupAbort($"{Name} does not match the checksum given with --sha256 (the file is {Sha256}). Nothing was changed; download the package again.");
                io.Ok($"{Name}: checksum matches --sha256");
                verified = true;
            }
            string sums = new[] { "SHA256SUMS", "SHA256SUMS.txt" }.Select(n => Path.Combine(Path.GetDirectoryName(FullPath), n)).FirstOrDefault(File.Exists);
            if (sums != null)
            {
                string listed = ListedDigest(sums, Name);
                if (listed == null) io.Warn($"{Path.GetFileName(sums)} beside the package does not list {Name}, so the package was not checked against it.");
                else if (listed != Sha256) throw new SetupAbort($"{Name} does not match its checksum in {Path.GetFileName(sums)} (the file is {Sha256}, the list says {listed}). Nothing was changed; download the package again.");
                else { io.Ok($"{Name}: checksum matches {Path.GetFileName(sums)}"); verified = true; }
            }
            if (!verified)
                io.Warn($"No published checksum to check {Name} against: no --sha256, and no SHA256SUMS beside it that lists it. Setup cannot tell whether it is the file Colony Nexus released. Put the release's SHA256SUMS beside the zip or pass --sha256 <checksum> (the download scripts do this). Its SHA-256 is {Sha256}.");
        }

        // "<sha256>  <name>" or "<sha256> *<name>" lines, as sha256sum writes them.
        internal static string ListedDigest(string sumsFile, string name)
        {
            foreach (string line in File.ReadAllLines(sumsFile))
            {
                Match m = Regex.Match(line.Trim().TrimStart((char)0xFEFF), @"^([0-9A-Fa-f]{64})\s+\*?(.+)$");
                if (m.Success && string.Equals(m.Groups[2].Value.Trim(), name, StringComparison.OrdinalIgnoreCase)) return m.Groups[1].Value.ToLowerInvariant();
            }
            return null;
        }

        private string ReadVersion(SetupIo io)
        {
            using ZipArchive z = Open();
            string exe = SetupServer.AddonExe, os = SetupServer.Windows ? "win" : "linux";
            bool hasExe = z.GetEntry(exe) != null, hasDll = z.GetEntry("KMHServerAddon.dll") != null;
            if (hasExe && !hasDll)
                throw new SetupAbort($"{Name} is the single-file build. Setup installs the self-contained build: use the {os}-x64-selfcontained zip of the same release.");
            if (!hasExe)
                throw new SetupAbort($"{Name} has no {exe}, so it is not a Colony Nexus server package for this computer. Use the {os}-x64-selfcontained zip from the Colony Nexus release, not GitHub's 'Source code' zip.");
            string tmp = Path.Combine(Path.GetTempPath(), "cn-setup-" + Guid.NewGuid().ToString("N") + ".dll");
            try
            {
                z.GetEntry("KMHServerAddon.dll").ExtractToFile(tmp);
                string v = FileVersionInfo.GetVersionInfo(tmp).ProductVersion ?? "unknown";
                io.Ok($"{Name}: Colony Nexus {v}");
                return v;
            }
            finally { SetupRwt.TryDelete(tmp); }
        }

        // KMHServerAddon.dll's version; for a single-file program its version resource, else (a Linux program has none)
        // the version of the KMHServerAddon.dll bundled inside it.
        public static string InstalledVersion(string dir)
        {
            string dll = Path.Combine(dir, "KMHServerAddon.dll"), exe = Path.Combine(dir, SetupServer.AddonExe);
            try
            {
                if (File.Exists(dll)) return FileVersionInfo.GetVersionInfo(dll).ProductVersion ?? "unknown";
                if (!File.Exists(exe)) return "none";
                string v = FileVersionInfo.GetVersionInfo(exe).ProductVersion;
                if (string.IsNullOrEmpty(v) || !char.IsDigit(v[0])) v = BundledVersion(exe);
                return !string.IsNullOrEmpty(v) && char.IsDigit(v[0]) ? v : "unknown";
            }
            catch { return "unknown"; }
        }

        // A .NET single-file host keeps its bundle header's offset just before this marker (SHA-256 of ".net core bundle").
        private static readonly byte[] BundleMarker =
        {
            0x8b, 0x12, 0x02, 0xb9, 0x6a, 0x61, 0x20, 0x38, 0x72, 0x7b, 0x93, 0x02, 0x14, 0xd7, 0xa0, 0x32,
            0x13, 0xf5, 0xb9, 0xe6, 0xef, 0xae, 0x33, 0x18, 0xee, 0x3b, 0x2d, 0xce, 0x24, 0xb3, 0x6a, 0xae,
        };

        private static string BundledVersion(string exe)
        {
            byte[] b = File.ReadAllBytes(exe);
            int at = b.AsSpan().IndexOf(BundleMarker);
            if (at < 8) return null;
            int p = checked((int)BitConverter.ToInt64(b, at - 8));
            int major = BitConverter.ToInt32(b, p), count = BitConverter.ToInt32(b, p + 8);
            p += 12;
            ReadName(b, ref p);
            if (major >= 2) p += 40;
            for (int i = 0; i < count; i++)
            {
                long offset = BitConverter.ToInt64(b, p), size = BitConverter.ToInt64(b, p + 8), packed = 0;
                p += 16;
                if (major >= 6) { packed = BitConverter.ToInt64(b, p); p += 8; }
                p += 1;
                if (ReadName(b, ref p) != "KMHServerAddon.dll") continue;
                var dll = new MemoryStream();
                if (packed > 0) using (var d = new DeflateStream(new MemoryStream(b, checked((int)offset), checked((int)packed)), CompressionMode.Decompress)) d.CopyTo(dll);
                else dll.Write(b, checked((int)offset), checked((int)size));
                string tmp = Path.Combine(Path.GetTempPath(), "cn-setup-" + Guid.NewGuid().ToString("N") + ".dll");
                try { File.WriteAllBytes(tmp, dll.ToArray()); return FileVersionInfo.GetVersionInfo(tmp).ProductVersion; }
                finally { SetupRwt.TryDelete(tmp); }
            }
            return null;
        }

        private static string ReadName(byte[] b, ref int p)
        {
            int len = 0, shift = 0;
            while (true) { byte x = b[p++]; len |= (x & 0x7f) << shift; shift += 7; if (x < 0x80) break; }
            string s = Encoding.UTF8.GetString(b, p, len);
            p += len;
            return s;
        }
    }
}
