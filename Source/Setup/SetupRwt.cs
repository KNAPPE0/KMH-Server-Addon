using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;

namespace KMHServerAddon.Setup
{
    internal sealed class RwtRelease
    {
        public string Version, Tag, RimWorld, WinX64Sha256, LinuxX64Sha256, WinExeSha256, LinuxExeSha256, Note;
        public bool Newest;
        public string Sha256For(bool windows) => windows ? WinX64Sha256 : LinuxX64Sha256;
        public string ExeSha256For(bool windows) => windows ? WinExeSha256 : LinuxExeSha256;
    }

    // A release zip read once: the release is named by these bytes, and the server is extracted from them.
    internal sealed class RwtZip
    {
        public RwtRelease Release;
        public byte[] Bytes;
        public string Sha256;
    }

    // Only the RWT releases this build was tested with, never "latest". Zip digests are GitHub's release-asset digests;
    // each server executable's digest was read from inside that same official zip.
    internal static class SetupRwt
    {
        public const string ReleaseBase = "https://github.com/RimWorld-Together/Rimworld-Together/releases/download/";

        public static readonly RwtRelease[] Releases =
        {
            new RwtRelease { Version = "26.12.31.1", Tag = "26.12.31.1", RimWorld = "1.7", Newest = true,
                WinX64Sha256 = "28c1388975a494736eaf5f28e6a31085ae651c7808b4a08b16e51e532115f4f0",
                LinuxX64Sha256 = "3ec21a0406439bff7452dafcaa3eb68df612d66e12592386916690432abfede7",
                WinExeSha256 = "5eab18eb2c8f147c57e3c9c9f9a588113cc4dac4f22e78ccdc98353e2fe49b07",
                LinuxExeSha256 = "9960e627e5d4d8193c767c6e53266c961681a892da1fd7e6d2a18a832d1616f2",
                Note = "the newest RimWorld Together for RimWorld 1.7 (needs Colony Nexus 1.4.1 or newer)" },
            new RwtRelease { Version = "26.11.21.1 (1)", Tag = "26.11.21.1_(1)", RimWorld = "1.7",
                WinX64Sha256 = "c2abf1b404748fe4b3e54d26fdf6d84f2cd132a79e50de5b40e1ca128d8bc294",
                LinuxX64Sha256 = "c1d7ccc9042bff8b8ab9612f27e56885f874ed459b2cc76976f1f48a795a2095",
                WinExeSha256 = "039f4b1788c6f09ca2d086018af32c94c918d96056b7457103178776d58b322b",
                LinuxExeSha256 = "92470e3f1a68e43cfbd9b3cd619627615b59f54f4b119b0b0baf48e94e4583ea",
                Note = "an older RimWorld 1.7 release (needs Colony Nexus 1.4.0 or newer)" },
            new RwtRelease { Version = "26.11.21.1", Tag = "26.11.21.1", RimWorld = "1.7",
                WinX64Sha256 = "e3d03f348c4000f43c9838c0aa0d1b9033a66ca8b33c3787b6102547014066e5",
                LinuxX64Sha256 = "87fc2af7da48fddea3c1b8657e935d489d50ba454d245c43baee11bd377fe30b",
                WinExeSha256 = "5f8bde95bbe87b4c4c3fae34558f119fe7d34c439f8caffe74e6751f35e1c4d7",
                LinuxExeSha256 = "01e700a97ed12368bc5a3771ae57a47ed6795a769fadcd199631526db5d5870f",
                Note = "the first 26.11.21.1 build" },
            new RwtRelease { Version = "26.11.2.1", Tag = "26.11.2.1", RimWorld = "1.7",
                WinX64Sha256 = "87bbf4e0fa3f37cf87a7f579bbd486040314d024311fb20086c638ea0a4accb7",
                LinuxX64Sha256 = "e865545d82025532251e43b03aee9cc596947664d2fd614d0e1984995bcc5ee1",
                WinExeSha256 = "1eb52be49d7b3fdd430295b56cc8cc47692bcf552b14d06466d029de068fbc6e",
                LinuxExeSha256 = "1733c1577355142b8d0b88edab8dd66574d8633dcb9ef442a1c35fc14e212cf6",
                Note = "an older RimWorld 1.7 release" },
            new RwtRelease { Version = "26.10.15.1", Tag = "26.10.15.1", RimWorld = "1.6", Newest = true,
                WinX64Sha256 = "fdebc2ccd6789b4bd33fbd6941d2ea8b41f8a0d063c30db09abcfb851fec18a1",
                LinuxX64Sha256 = "4a37fe26e778f6db40457138752ef86549b1d60fb8de697bec09a5e2e5e4e6a3",
                WinExeSha256 = "ef8e9acaf32ce4af5863295300254c25e8dd5388c39f59ce2b4ffd80eff04ac6",
                LinuxExeSha256 = "d46da05d027719cea9bdd6671a8903470ca30b54c0dbe2afd460f89e5c4f9e44",
                Note = "the newest RimWorld Together for RimWorld 1.6" },
        };

        public static RwtRelease NewestFor(string rimworld) => Releases.FirstOrDefault(r => r.RimWorld == rimworld && r.Newest);

        public static RwtRelease ByVersion(string v) => Releases.FirstOrDefault(r => string.Equals(r.Version, v, StringComparison.OrdinalIgnoreCase)
                                                                             || string.Equals(r.Tag, v, StringComparison.OrdinalIgnoreCase));

        public static RwtRelease ByDigest(string sha256, bool windows) =>
            Releases.FirstOrDefault(r => string.Equals(r.Sha256For(windows), sha256, StringComparison.OrdinalIgnoreCase));

        public static RwtRelease ByExeDigest(string sha256, bool windows) =>
            Releases.FirstOrDefault(r => string.Equals(r.ExeSha256For(windows), sha256, StringComparison.OrdinalIgnoreCase));

        public static string AssetName(bool windows) => windows ? "Server-win-x64.zip" : "Server-linux-x64.zip";

        public static string ServerExeName(bool windows) => windows ? "RTServer.exe" : "RTServer";

        public static string Url(RwtRelease r, bool windows) => ReleaseBase + Uri.EscapeDataString(r.Tag) + "/" + AssetName(windows);

        public static string Sha256Of(string file)
        {
            using var sha = SHA256.Create();
            using var s = File.OpenRead(file);
            return Convert.ToHexString(sha.ComputeHash(s)).ToLowerInvariant();
        }

        public static string Sha256Of(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        // Downloaded into memory and checked there: nothing is written before the checksum matches.
        public static RwtZip Download(RwtRelease r, bool windows, SetupIo io)
        {
            string url = Url(r, windows);
            io.Say($"  Downloading {AssetName(windows)} for RimWorld Together {r.Version}");
            io.Say($"  from {url}");
            var buffer = new MemoryStream();
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("ColonyNexusSetup/" + KmhVersion.Display);
                using HttpResponseMessage resp = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                if (!resp.IsSuccessStatusCode) throw new SetupAbort($"The download failed (HTTP {(int)resp.StatusCode}). Check your internet connection, or download {AssetName(windows)} for {r.Version} from https://github.com/RimWorld-Together/Rimworld-Together/releases yourself and run setup with --rwt-zip <file>.");
                long total = resp.Content.Headers.ContentLength ?? -1;
                using Stream src = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
                var buf = new byte[1 << 16];
                long got = 0; int lastTenth = -1, n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    buffer.Write(buf, 0, n);
                    got += n;
                    if (total > 0 && (int)(got * 10 / total) != lastTenth) { lastTenth = (int)(got * 10 / total); Console.Write($"\r  {lastTenth * 10,3}%"); }
                }
                Console.WriteLine();
            }
            byte[] bytes = buffer.ToArray();
            string actual = Sha256Of(bytes);
            if (!string.Equals(actual, r.Sha256For(windows), StringComparison.OrdinalIgnoreCase))
                throw new SetupAbort($"The downloaded file does not match RimWorld Together {r.Version}'s published checksum, so nothing was written or installed. Try again later; if it keeps happening, the release may have been replaced - tell the Colony Nexus team.");
            io.Ok($"checksum verified (SHA-256 {actual.Substring(0, 16)}...)");
            return new RwtZip { Release = r, Bytes = bytes, Sha256 = actual };
        }

        // Only a file whose checksum is a release we know is accepted; the caller learns which release it is.
        public static RwtZip VerifyLocal(string zip, bool windows, SetupIo io)
        {
            if (!File.Exists(zip)) throw new SetupAbort($"No file at {zip}.");
            byte[] bytes = File.ReadAllBytes(zip);
            string actual = Sha256Of(bytes);
            RwtRelease r = ByDigest(actual, windows);
            if (r == null)
            {
                RwtRelease other = ByDigest(actual, !windows);
                throw new SetupAbort(other != null
                    ? $"{Path.GetFileName(zip)} is RimWorld Together {other.Version} for {(windows ? "Linux" : "Windows")}, not for this computer. Use {AssetName(windows)}."
                    : $"{Path.GetFileName(zip)} is not a RimWorld Together server release this setup knows (SHA-256 {actual.Substring(0, 16)}...). Use the {AssetName(windows)} of one of: {string.Join(", ", Releases.Select(x => x.Version))}.");
            }
            io.Ok($"{Path.GetFileName(zip)} is RimWorld Together {r.Version} (checksum verified)");
            return new RwtZip { Release = r, Bytes = bytes, Sha256 = actual };
        }

        // What setup installed, by the executable's own digest: later checks name the release without a hand-kept list.
        public const string InstalledRecord = ".colony-nexus-rwt.json";

        // Extracts only plain file names; anything with a path, or a name we don't expect, is refused rather than written.
        public static void ExtractServer(RwtZip zip, string dir, bool windows, SetupIo io)
        {
            string want = ServerExeName(windows);
            using var z = new ZipArchive(new MemoryStream(zip.Bytes, writable: false), ZipArchiveMode.Read);
            ZipArchiveEntry e = z.Entries.FirstOrDefault(x => string.Equals(x.FullName.Replace('\\', '/').TrimStart('/').Split('/').Last(), want, StringComparison.Ordinal)
                                                         && !x.FullName.Contains(".."));
            if (e == null) throw new SetupAbort($"RimWorld Together {zip.Release.Version} has no {want} inside its zip.");
            string target = Path.Combine(dir, want);
            string tmp = target + ".setup-new";
            e.ExtractToFile(tmp, overwrite: true);
            if (File.Exists(target)) File.Replace(tmp, target, target + ".setup-old", ignoreMetadataErrors: true);
            else File.Move(tmp, target);
            TryDelete(target + ".setup-old");
            if (!windows) MakeExecutable(target);
            SetupServer.WriteJson(Path.Combine(dir, InstalledRecord),
                new Newtonsoft.Json.Linq.JObject { ["version"] = zip.Release.Version, ["sha256"] = Sha256Of(target), ["zip_sha256"] = zip.Sha256 }, keepBackup: false);
            io.Ok($"installed {want}");
        }

        public static void MakeExecutable(string path)
        {
            if (OperatingSystem.IsWindows()) return;
            try
            {
                File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute);
            }
            catch { }
        }

        public static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
    }
}
